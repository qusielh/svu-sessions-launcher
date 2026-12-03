using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace SvuVoiceHelper;

/// <summary>
/// Minimal 8 kHz / 16-bit / mono waveOut player. Accepts PCM buffers and writes them to the
/// device as buffers free up, keeping latency low.
/// </summary>
internal sealed class WavePlayer : IDisposable
{
    private const int SessionAttemptsMax = 12;
    private const int BufferCount = 4;

    private readonly IntPtr _hwo;

    // WinMM keeps the WAVEHDR pointer until the buffer completes. A managed
    // field can move in a compacting GC, and the driver's WHDR_DONE update then
    // lands on the stale address: every buffer stays queued forever and the
    // audio dies with no error. All headers live in this one pinned blittable
    // array so their addresses never change.
    private readonly Native.WAVEHDR[] _headers;
    private readonly GCHandle _headerPin;
    private readonly IntPtr _headerPtr;
    private readonly uint _headerBytes;

    private readonly ConcurrentQueue<Buffer> _free = new();
    private readonly List<Buffer> _all = new();
    private readonly object _sync = new();
    private SessionVolume? _session;
    private float _gain = 1f;
    private float _level;
    private bool _muted;
    private bool _attaching;
    private int _sessionAttempts;
    private long _nextSessionAttempt;
    private volatile bool _closed;
    private long _lastCompletionMs;
    private long _lastStallLogMs;
    private long _starvedBlocks;
    private long _prepareFailures;
    private long _writeFailures;
    private long _unprepareFailures;

    /// <summary>Blocks dropped because no device buffer freed within 40 ms.</summary>
    public long StarvedBlocks => Interlocked.Read(ref _starvedBlocks);

    /// <summary>Blocks whose <c>waveOutPrepareHeader</c> call failed.</summary>
    public long PrepareFailures => Interlocked.Read(ref _prepareFailures);

    /// <summary>Blocks whose <c>waveOutWrite</c> call failed.</summary>
    public long WriteFailures => Interlocked.Read(ref _writeFailures);

    private sealed class Buffer
    {
        public int Index;
        public IntPtr Data;
        public int Capacity;
        public bool Prepared;
        public bool Queued;

        // Unscaled PCM, kept so gain can be baked into each buffer once.
        public byte[]? Raw;
        public int Length;
    }

    public WavePlayer()
    {
        var fmt = new Native.WAVEFORMATEX
        {
            wFormatTag = 1,
            nChannels = 1,
            nSamplesPerSec = 8000,
            nAvgBytesPerSec = 16000,
            nBlockAlign = 2,
            wBitsPerSample = 16,
            cbSize = 0
        };
        int rc = Native.waveOutOpen(out _hwo, Native.WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
        if (rc != 0)
            throw new InvalidOperationException($"waveOutOpen failed: {rc}.");

        _headerBytes = (uint)Marshal.SizeOf<Native.WAVEHDR>();
        _headers = new Native.WAVEHDR[BufferCount];
        _headerPin = GCHandle.Alloc(_headers, GCHandleType.Pinned);
        _headerPtr = _headerPin.AddrOfPinnedObject();

        // The stream now exists, so our audio session should exist too. Controlling
        // that session makes volume/mute changes instantaneous (the mixer applies
        // them to audio that is already playing). WinMM can take a moment to
        // register the session, so this is retried from Play/SetVolume below.
        TryAttachSession(force: true);
        _lastCompletionMs = Environment.TickCount64;

        // Four buffers (one decoded TrueSpeech frame each, 240 ms, so about
        // 960 ms peak) absorb jitter without putting a noticeable delay between
        // the slider and the ear. A starved queue drops instead of stalling the
        // stdin reader.
        for (int i = 0; i < BufferCount; i++)
        {
            var b = new Buffer
            {
                Index = i,
                Data = Marshal.AllocHGlobal(8192),
                Capacity = 8192
            };
            _all.Add(b);
            _free.Enqueue(b);
        }
    }

    /// <summary>
    /// Queue one PCM buffer for playback. Never blocks for long: real-time audio must be
    /// dropped rather than stall the reader (a blocked reader stalls the whole session).
    /// </summary>
    public bool Play(byte[] pcm, int length)
    {
        if (length <= 0 || _closed) return false;
        TryAttachSession(force: false);
        Buffer? buf = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!_closed)
        {
            Reclaim();
            if (_free.TryDequeue(out buf)) break;
            Thread.Sleep(1);
            if (sw.ElapsedMilliseconds > 40)
            {
                // Drop the block, keep the pipe moving. A run of these means the
                // device stopped completing buffers; record it instead of going
                // silent with no evidence.
                long dropped = Interlocked.Increment(ref _starvedBlocks);
                long now = Environment.TickCount64;
                long lastDone = Interlocked.Read(ref _lastCompletionMs);
                if (dropped == 1 || dropped % 500 == 0
                    || (now - lastDone >= 1000
                        && now - Interlocked.Read(ref _lastStallLogMs) >= 5000))
                {
                    Interlocked.Exchange(ref _lastStallLogMs, now);
                    Log($"starved: no free buffer after 40 ms, dropped block total={dropped} "
                        + $"sinceLastCompletionMs={now - lastDone} queued={CountQueued()}");
                }
                return false;
            }
        }
        if (buf == null || _closed) return false;

        if (length > buf.Capacity) length = buf.Capacity;
        if (buf.Raw is null || buf.Raw.Length < length) buf.Raw = new byte[buf.Capacity];
        Array.Copy(pcm, buf.Raw, length);
        buf.Length = length;
        WriteScaled(buf);

        // A reused header must start clean. The old code left Prepared=true
        // after a failed write and then overwrote the header on the next use;
        // preparing an already-prepared header can fail and wedge that buffer.
        // The header stays in the pinned array; its address must not change
        // while WinMM owns it.
        _headers[buf.Index] = new Native.WAVEHDR
        {
            lpData = buf.Data,
            dwBufferLength = (uint)length
        };
        buf.Prepared = false;

        IntPtr header = HeaderAddress(buf.Index);
        int prepare = Native.waveOutPrepareHeader(_hwo, header, _headerBytes);
        if (prepare != 0)
        {
            long failures = Interlocked.Increment(ref _prepareFailures);
            if (failures == 1 || failures % 100 == 0)
            {
                Log($"waveOutPrepareHeader failed rc={prepare} total={failures}");
            }

            _headers[buf.Index] = default;
            _free.Enqueue(buf);
            return false;
        }
        buf.Prepared = true;

        int write = Native.waveOutWrite(_hwo, header, _headerBytes);
        if (write != 0)
        {
            long failures = Interlocked.Increment(ref _writeFailures);
            if (failures == 1 || failures % 100 == 0)
            {
                Log($"waveOutWrite failed rc={write} total={failures} queued={CountQueued()}");
            }

            // Return the buffer to a known state: an unprepared header with no
            // flags, so the next Play cannot inherit this failure.
            Native.waveOutUnprepareHeader(_hwo, header, _headerBytes);
            buf.Prepared = false;
            buf.Queued = false;
            _headers[buf.Index] = default;
            _free.Enqueue(buf);
            return false;
        }

        buf.Queued = true;
        return true;
    }

    private int CountQueued()
    {
        int count = 0;
        foreach (var b in _all)
        {
            if (b.Queued) count++;
        }
        return count;
    }

    /// <summary>Address of a header inside the pinned array; stable for the player's lifetime.</summary>
    private IntPtr HeaderAddress(int index)
        => IntPtr.Add(_headerPtr, checked(index * (int)_headerBytes));

    private static void Log(string message)
    {
        Console.Error.WriteLine("wave out: " + message);
    }

    /// <summary>
    /// Applies the current gain/mute to future frames and, when the Core Audio
    /// session is available, to audio that is already playing. The session path
    /// makes 0–100% and mute instantaneous; everything above 100% is baked into
    /// new samples because a session master volume caps at 1.0.
    /// </summary>
    public void SetVolume(float gain, bool muted)
    {
        if (_closed) return;

        bool wasMuted;
        float targetGain;
        lock (_sync)
        {
            wasMuted = _muted;
            _gain = gain < 0f ? 0f : gain > 4f ? 4f : gain;
            _muted = muted;
            targetGain = _gain;
        }

        TryAttachSession(force: false);

        SessionVolume? session;
        lock (_sync)
        {
            session = _session;
        }

        if (session is null)
        {
            return;
        }

        float targetLevel = muted ? 0f : Math.Min(targetGain, 1f);
        if (muted && !wasMuted)
        {
            RampLevel(session, _level, 0f);
            session.SetMuted(true);
            _level = 0f;
        }
        else if (!muted && wasMuted)
        {
            session.SetMuted(false);
            session.SetLevel(0f);
            _level = 0f;
            RampLevel(session, 0f, targetLevel);
        }
        else if (!muted)
        {
            session.SetLevel(targetLevel);
            _level = targetLevel;
        }
        else
        {
            session.SetLevel(0f);
            _level = 0f;
        }
    }

    private static void RampLevel(SessionVolume session, float from, float to)
    {
        const int steps = 5;
        for (int i = 1; i <= steps; i++)
        {
            session.SetLevel(from + (to - from) * i / steps);
            Thread.Sleep(5);
        }
    }

    private void WriteScaled(Buffer buf)
    {
        int length = buf.Length;
        byte[] raw = buf.Raw!;
        float gain;
        lock (_sync)
        {
            // With a session the mixer owns 0–1 and mute; without one the samples
            // must carry the whole setting so silence still works.
            gain = _session is not null
                ? (_gain > 1f ? _gain : 1f)
                : (_muted ? 0f : _gain);
        }

        if (gain <= 0f)
        {
            for (int i = 0; i < length; i++)
            {
                Marshal.WriteByte(buf.Data, i, 0);
            }

            return;
        }

        if (Math.Abs(gain - 1f) < 0.0001f)
        {
            for (int i = 0; i < length; i++)
            {
                Marshal.WriteByte(buf.Data, i, raw[i]);
            }

            return;
        }

        for (int i = 0; i + 1 < length; i += 2)
        {
            short s = (short)(raw[i] | (raw[i + 1] << 8));
            double scaled = s * (double)gain;
            if (gain > 1f)
            {
                scaled = SoftLimit(scaled);
            }

            int v = (int)Math.Round(scaled);
            if (v > 32767) v = 32767;
            if (v < -32768) v = -32768;
            Marshal.WriteByte(buf.Data, i, (byte)(v & 0xFF));
            Marshal.WriteByte(buf.Data, i + 1, (byte)((v >> 8) & 0xFF));
        }
    }

    /// <summary>
    /// Rounds off peaks above <c>0.73 FS</c> instead of clipping them, so boosting
    /// past 100% stays loud without turning loud speech into square-wave distortion.
    /// The curve is linear up to the knee and asymptotes to ±32767 above it.
    /// </summary>
    private static double SoftLimit(double value)
    {
        const double knee = 24000.0;
        const double range = 32767.0 - knee;
        if (value > knee)
        {
            return knee + range * Math.Tanh((value - knee) / range);
        }

        if (value < -knee)
        {
            return -knee - range * Math.Tanh((-value - knee) / range);
        }

        return value;
    }

    /// <summary>
    /// Attaches this process's Core Audio session, retrying briefly because WinMM
    /// can create the session a moment after <c>waveOutOpen</c>. Applying the
    /// current state on attach also overwrites any mixer volume/mute Windows
    /// persisted from a previous run.
    /// </summary>
    private void TryAttachSession(bool force)
    {
        lock (_sync)
        {
            if (_session is not null || _attaching || _sessionAttempts >= SessionAttemptsMax)
            {
                return;
            }

            long now = Environment.TickCount64;
            if (!force && now < _nextSessionAttempt)
            {
                return;
            }

            _nextSessionAttempt = now + 750;
            _sessionAttempts++;
            _attaching = true;
        }

        SessionVolume? session = SessionVolume.TryCreate();
        lock (_sync)
        {
            _attaching = false;
            if (session is null || _session is not null)
            {
                return;
            }

            _session = session;
            float level = _muted ? 0f : Math.Min(_gain, 1f);
            session.SetLevel(level);
            session.SetMuted(_muted);
            _level = level;
        }

        Console.Error.WriteLine(force
            ? "SvuVoiceHelper: session volume ready"
            : "SvuVoiceHelper: session volume attached after retry");
    }

    private void Reclaim()
    {
        foreach (var b in _all)
        {
            if (b.Queued && (_headers[b.Index].dwFlags & Native.WHDR_DONE) != 0)
            {
                int rc = Native.waveOutUnprepareHeader(_hwo, HeaderAddress(b.Index), _headerBytes);
                if (rc != 0)
                {
                    // Do not return a buffer the driver may still own; retry on
                    // the next pass and leave a trace if it never recovers.
                    long failures = Interlocked.Increment(ref _unprepareFailures);
                    if (failures == 1 || failures % 100 == 0)
                    {
                        Log($"waveOutUnprepareHeader failed rc={rc} total={failures}");
                    }
                    continue;
                }

                b.Prepared = false;
                b.Queued = false;
                _headers[b.Index] = default;
                Interlocked.Exchange(ref _lastCompletionMs, Environment.TickCount64);
                _free.Enqueue(b);
            }
        }
    }

    public void Dispose()
    {
        _closed = true;
        try { Native.waveOutReset(_hwo); } catch { }
        Thread.Sleep(50);
        foreach (var b in _all)
        {
            if (b.Prepared)
                Native.waveOutUnprepareHeader(_hwo, HeaderAddress(b.Index), _headerBytes);
            if (b.Data != IntPtr.Zero) Marshal.FreeHGlobal(b.Data);
        }
        Native.waveOutClose(_hwo);
        if (_headerPin.IsAllocated) _headerPin.Free();

        Log($"closed: starved={StarvedBlocks} prepareFailures={PrepareFailures} "
            + $"writeFailures={WriteFailures} unprepareFailures={Interlocked.Read(ref _unprepareFailures)}");
    }
}
