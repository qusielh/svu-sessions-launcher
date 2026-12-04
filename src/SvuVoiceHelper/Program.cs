using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SvuVoiceHelper;

/// <summary>
/// SvuVoiceHelper — a tiny 32-bit process that decodes incoming tutor voice (DSP Group
/// TrueSpeech, WAVE_FORMAT 0x0022) to PCM and plays it. It exists because the TrueSpeech ACM
/// codec ships only as 32-bit (SysWOW64\tssoft32.acm) while the main launcher is 64-bit.
///
/// Protocol (stdin): a stream of records [uint32 little-endian length][type byte][payload],
/// where the type byte is 0 for an audio frame and 1 for an ASCII command line
/// ("VOL &lt;muted&gt; &lt;gain&gt;", gain 0..4). The audio frame bytes are a full Linktivity voice frame:
///   [u16 count][u16 strLen][node (strLen-4-1 bytes + NUL)] [em]
///   em = ["10 04"][u16 innerLen][00 02][10 zero][b[0..5]=voice hdr incl. tag][256 TrueSpeech]
/// The 256-byte TrueSpeech payload begins at frame offset strLen + 21 (it is the final 256
/// bytes of the frame). A bare payload (already-stripped codec bytes) is also accepted.
/// The helper never opens any capture device — it is decode/playback only.
/// Volume and mute are applied through the helper's own Core Audio session, which acts on
/// audio that is already playing; software gain is only used above 100% (session volume
/// cannot exceed 1.0). The launcher delivers commands on a dedicated control pipe
/// (<c>--control &lt;name&gt;</c>) so they never queue behind audio on stdin.
///
/// Test modes:
///   --wav &lt;out.wav&gt;  decode stdin records to a WAV file instead of playing.
///   --file &lt;log&gt;     read captured frames from a session-debug.log and (play or --wav).
///   --probe           print every render session's pid, volume and mute state.
///   --stress &lt;sec&gt;    play a quiet 440 Hz tone through waveOut at real time and report
///                     starvation/failure counters; add --frame to feed the live 240 ms
///                     voice-frame unit instead of 30 ms codec blocks, --double to feed two
///                     units per tick, and --gc to request a compacting GC about once per
///                     second (the header-move condition behind the 2026-12-03 device wedge).
/// </summary>
internal static class Program
{
    private const int TotalBlocksSafetyCap = 4096;

    /// <summary>Record type byte: the payload is a raw audio frame.</summary>
    private const byte RecordFrame = 0;

    /// <summary>Record type byte: the payload is an ASCII command line.</summary>
    private const byte RecordCommand = 1;

    private static int Main(string[] args)
    {
        string? wavOut = null;
        string? fileIn = null;
        string? controlName = null;
        int stressSeconds = 0;
        bool doubleStream = false;
        bool forceGc = false;
        bool frameMode = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--probe": SessionVolume.Probe(); return 0;
                case "--wav": if (i + 1 < args.Length) wavOut = args[++i]; break;
                case "--file": if (i + 1 < args.Length) fileIn = args[++i]; break;
                case "--control": if (i + 1 < args.Length) controlName = args[++i]; break;
                case "--stress":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out int seconds))
                    {
                        stressSeconds = Math.Clamp(seconds, 1, 3600);
                    }
                    break;
                case "--double": doubleStream = true; break;
                case "--gc": forceGc = true; break;
                case "--frame": frameMode = true; break;
            }
        }

        if (stressSeconds > 0)
        {
            return RunStress(stressSeconds, doubleStream, forceGc, frameMode);
        }

        try
        {
            using var decoder = new TrueSpeechDecoder();
            IntPtr pDst = Marshal.AllocHGlobal(65536);
            try
            {
                if (fileIn != null)
                    return RunFile(fileIn, wavOut, decoder, pDst);
                return RunStdin(wavOut, controlName, decoder, pDst);
            }
            finally { Marshal.FreeHGlobal(pDst); }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("SvuVoiceHelper: " + ex.Message);
            return 1;
        }
    }

    private static int RunStdin(string? wavOut, string? controlName, TrueSpeechDecoder decoder, IntPtr pDst)
    {
        Stream sink = Console.OpenStandardInput();
        FileStream? wav = null;
        BinaryWriter? bw = null;
        WavePlayer? player = null;
        if (wavOut != null) { wav = OpenWav(wavOut); bw = new BinaryWriter(wav); }
        else player = new WavePlayer();

        byte[] lenBuf = new byte[4];
        long pcmTotal = 0;
        // Current volume/mute, shared with the control pipe (which is how the
        // launcher delivers changes; stdin only carries audio in normal use).
        var volState = new VolState { Gain = 1.0f, Muted = false };

        if (controlName != null && player != null)
        {
            try
            {
                var control = new NamedPipeClientStream(".", controlName, PipeDirection.In);
                control.Connect(4000);
                StartControlReader(control, volState, player);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("SvuVoiceHelper: control pipe: " + ex.Message);
            }
        }

        try
        {
            while (true)
            {
                if (!ReadExact(sink, lenBuf, 4)) break;
                uint len = BitConverter.ToUInt32(lenBuf, 0);
                if (len == 0 || len > 1 << 20) break;
                byte[] payload = new byte[len];
                if (!ReadExact(sink, payload, (int)len)) break;

                if (payload[0] == RecordCommand)
                {
                    string command = System.Text.Encoding.ASCII.GetString(payload, 1, payload.Length - 1).Trim();
                    ApplyCommand(command, volState, player);
                    continue;
                }

                bool muted;
                float gain;
                lock (volState)
                {
                    muted = volState.Muted;
                    gain = volState.Gain;
                }

                PlayPayload(payload, 1, payload.Length - 1, decoder, pDst, player, bw, ref pcmTotal, muted, gain);
            }
        }
        finally
        {
            if (bw != null) { FinalizeWav(wav!, bw); wav!.Dispose(); }
            player?.Dispose();
        }
        return 0;
    }

    /// <summary>
    /// Plays a synthetic tone through the real <see cref="WavePlayer"/> for a bounded time.
    /// This isolates the Windows audio path from the socket, the TrueSpeech decoder, and the
    /// launcher queue. <paramref name="doubleStream"/> feeds two blocks per tick, matching two
    /// simultaneous senders; a healthy single-stream run reports zero starvation.
    /// <paramref name="frameMode"/> feeds the live 240 ms voice-frame unit; without it the
    /// 30 ms codec-block unit is used. <paramref name="forceGc"/> requests a compacting GC
    /// about once per second. That is the condition that moves an unpinned managed
    /// <c>WAVEHDR</c> while WinMM still owns its address, so it turns the 2026-12-03 device
    /// wedge into a one-minute reproduction.
    /// </summary>
    private static int RunStress(int seconds, bool doubleStream, bool forceGc, bool frameMode)
    {
        // The live path queues one 240 ms voice frame per device buffer (eight
        // 32-byte TrueSpeech blocks). The default 30 ms block mode is the old
        // codec-block feed and remains the finer-grained device check.
        int blockMs = frameMode ? 240 : 30;
        int blockBytes = blockMs * 16; // 8 kHz, 16-bit mono = 16 bytes/ms
        var block = new byte[blockBytes];
        for (int i = 0; i < blockBytes; i += 2)
        {
            // -60 dBFS: enough signal to exercise the mixer, quiet enough not to
            // disturb the owner during a long stress run.
            short sample = (short)(Math.Sin(2 * Math.PI * 440 * (i / 2) / 8000.0) * 32);
            block[i] = (byte)(sample & 0xFF);
            block[i + 1] = (byte)((sample >> 8) & 0xFF);
        }

        using var player = new WavePlayer();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long blocks = 0;
        long lastReport = 0;
        long forcedGcs = 0;
        long nextGcMs = 1000;
        Console.Error.WriteLine(
            $"stress: seconds={seconds} streams={(doubleStream ? 2 : 1)} blockMs={blockMs} "
            + $"gc={(forceGc ? "on" : "off")}");

        while (clock.Elapsed.TotalSeconds < seconds)
        {
            long tick = (long)(clock.Elapsed.TotalMilliseconds / blockMs);
            long targetBlock = tick * (doubleStream ? 2 : 1);
            while (blocks < targetBlock)
            {
                if (clock.Elapsed.TotalSeconds >= seconds + 5)
                {
                    // A blocked Play under doubled input must not turn a bounded
                    // test into a runaway loop.
                    break;
                }

                player.Play(block, block.Length);
                blocks++;
            }

            if (forceGc && clock.Elapsed.TotalMilliseconds >= nextGcMs)
            {
                // Blocking and compacting on purpose: this is the GC shape that
                // moved the old managed header. The pinned array must survive it.
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                forcedGcs++;
                nextGcMs += 1000;
                if (nextGcMs < clock.Elapsed.TotalMilliseconds)
                {
                    nextGcMs = (long)clock.Elapsed.TotalMilliseconds + 1000;
                }
            }

            if (blocks - lastReport >= 1000)
            {
                lastReport = blocks;
                Console.Error.WriteLine(
                    $"stress: elapsed={clock.Elapsed.TotalSeconds:F1}s blocks={blocks} "
                    + $"starved={player.StarvedBlocks} prepare={player.PrepareFailures} "
                    + $"write={player.WriteFailures} gc={forcedGcs}");
            }

            int sleep = blockMs - (int)(clock.Elapsed.TotalMilliseconds % blockMs);
            if (sleep > 0) System.Threading.Thread.Sleep(sleep);
        }

        // Let the last queued buffers finish before Dispose resets the device.
        System.Threading.Thread.Sleep(200);
        Console.Error.WriteLine(
            $"stress: done elapsed={clock.Elapsed.TotalSeconds:F1}s blocks={blocks} "
            + $"starved={player.StarvedBlocks} prepare={player.PrepareFailures} "
            + $"write={player.WriteFailures} gc={forcedGcs}");
        return player.WriteFailures == 0 && player.PrepareFailures == 0 ? 0 : 1;
    }

    private static int RunFile(string logPath, string? wavOut, TrueSpeechDecoder decoder, IntPtr pDst)
    {
        FileStream? wav = null;
        BinaryWriter? bw = null;
        WavePlayer? player = null;
        if (wavOut != null) { wav = OpenWav(wavOut); bw = new BinaryWriter(wav); }
        else player = new WavePlayer();

        long pcmTotal = 0;
        int frames = 0;
        try
        {
            foreach (var line in File.ReadLines(logPath))
            {
                var m = Regex.Match(line, @"voice full len=(\d+) hex=([0-9A-Fa-f]+)");
                if (!m.Success) continue;
                int len = int.Parse(m.Groups[1].Value);
                if (len != 315 && len != 319) continue;
                byte[] full = HexToBytes(m.Groups[2].Value);
                PlayPayload(full, 0, full.Length, decoder, pDst, player, bw, ref pcmTotal, false, 1.0f);
                frames++;
            }
        }
        finally
        {
            if (bw != null) { FinalizeWav(wav!, bw); wav!.Dispose(); }
            player?.Dispose();
        }
        Console.Error.WriteLine($"SvuVoiceHelper: {frames} frames, {pcmTotal} PCM bytes.");
        return 0;
    }

    /// <summary>One decoded voice frame: 240 ms at 8 kHz / 16-bit mono (3,840 PCM bytes).</summary>
    private const int PcmFrameBytes = 240 * 16;

    private static void PlayPayload(byte[] buffer, int offset, int count, TrueSpeechDecoder decoder, IntPtr pDst,
        WavePlayer? player, BinaryWriter? bw, ref long pcmTotal, bool muted, float gain)
    {
        byte[] payload = ExtractCodecPayload(buffer, offset, count);
        if (player == null)
        {
            // File capture has no device ring; a block at a time keeps the same
            // WAV bytes and still writes whatever a partial decode produced.
            for (int off = 0; off + TrueSpeechDecoder.CompressedBlockSize <= payload.Length; off += TrueSpeechDecoder.CompressedBlockSize)
            {
                int used = decoder.DecodeBlock(payload.AsSpan(off, TrueSpeechDecoder.CompressedBlockSize), pDst, 65536);
                if (used <= 0) continue;
                pcmTotal += used;
                byte[] pcm = new byte[used];
                Marshal.Copy(pDst, pcm, 0, used);

                // File output is a straight capture: bake the gain in.
                if (muted || gain <= 0f)
                {
                    Array.Clear(pcm, 0, pcm.Length);
                }
                else if (Math.Abs(gain - 1.0f) > 0.0001f)
                {
                    ApplyGain(pcm, gain);
                }

                bw?.Write(pcm);
            }
            return;
        }

        // Live playback queues one buffer per voice frame, not per 32-byte codec
        // block. Eight blocks decode to the 240 ms frame the ring is sized for
        // (4 x 240 ms = 960 ms); feeding 30 ms blocks gave it only 120 ms, which
        // is why a modest device stall dropped about 1,000 blocks in the
        // 2026-12-04 live session. A payload longer than one frame flushes at
        // each 240 ms boundary so latency and memory stay bounded.
        byte[] frame = new byte[PcmFrameBytes];
        int frameLength = 0;
        for (int off = 0; off + TrueSpeechDecoder.CompressedBlockSize <= payload.Length; off += TrueSpeechDecoder.CompressedBlockSize)
        {
            int used = decoder.DecodeBlock(payload.AsSpan(off, TrueSpeechDecoder.CompressedBlockSize), pDst, 65536);
            if (used <= 0) continue;
            pcmTotal += used;

            if (frameLength > 0 && frameLength + used > frame.Length)
            {
                player.Play(frame, frameLength);
                frameLength = 0;
            }

            if (used > frame.Length)
            {
                // Not reachable with 32-byte TrueSpeech blocks; play the whole
                // unit rather than truncating an unexpected codec result.
                byte[] large = new byte[used];
                Marshal.Copy(pDst, large, 0, used);
                player.Play(large, large.Length);
                continue;
            }

            Marshal.Copy(pDst, frame, frameLength, used);
            frameLength += used;
        }

        if (frameLength > 0)
        {
            // The player applies the current gain state (session volume plus
            // software above 100%), so the PCM stays unscaled here.
            player.Play(frame, frameLength);
        }
    }

    private static void ApplyGain(byte[] pcm, float gain)
    {
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(pcm[i] | (pcm[i + 1] << 8));
            int v = (int)(s * gain);
            if (v > 32767) v = 32767;
            if (v < -32768) v = -32768;
            pcm[i] = (byte)(v & 0xFF);
            pcm[i + 1] = (byte)((v >> 8) & 0xFF);
        }
    }

    private static void ApplyCommand(string command, VolState state, WavePlayer? player)
    {
        if (!command.StartsWith("VOL ", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string[] parts = command.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return;
        }

        bool.TryParse(parts[1], out bool muted);
        float gain;
        lock (state)
        {
            gain = state.Gain;
        }

        if (parts.Length >= 3
            && float.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsed))
        {
            gain = parsed < 0f ? 0f : parsed > 4f ? 4f : parsed;
        }

        lock (state)
        {
            state.Muted = muted;
            state.Gain = gain;
        }

        // Applies to audio already playing (session volume) and future frames.
        player?.SetVolume(gain, muted);
    }

    /// <summary>
    /// Reads volume/mute commands from the launcher's control pipe. This is separate from
    /// stdin on purpose: stdin can hold seconds of queued audio, and a command written
    /// behind it would only be seen after that audio had been accepted.
    /// </summary>
    private static void StartControlReader(Stream control, VolState state, WavePlayer player)
    {
        var thread = new System.Threading.Thread(() =>
        {
            byte[] lenBuf = new byte[4];
            try
            {
                while (true)
                {
                    if (!ReadExact(control, lenBuf, 4)) break;
                    uint len = BitConverter.ToUInt32(lenBuf, 0);
                    if (len == 0 || len > 1 << 16) break;
                    byte[] payload = new byte[len];
                    if (!ReadExact(control, payload, (int)len)) break;
                    if (payload[0] != RecordCommand) continue;
                    string command = System.Text.Encoding.ASCII.GetString(payload, 1, payload.Length - 1).Trim();
                    ApplyCommand(command, state, player);
                }
            }
            catch
            {
                // Launcher went away; stdin reaching EOF will end playback.
            }
            finally
            {
                try { control.Dispose(); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "voice-control"
        };
        thread.Start();
    }

    private sealed class VolState
    {
        public float Gain = 1.0f;
        public bool Muted = false;
    }

    /// <summary>
    /// Returns the TrueSpeech codec bytes from a voice frame. The frame is
    /// `[u16 count][u16 strLen][node...][em]` where `em` is the inner message: it begins with the
    /// "10 04" magic, then a 16-byte block that carries a 3-byte size at <c>em[2]</c>. After that
    /// 16-byte block comes a 5-byte voice header and then 256 bytes of TrueSpeech. The codec
    /// payload is therefore the final 256 bytes of the frame, i.e. starting at <c>strLen + 21</c>.
    /// Frames are validated against exactly the field values the player's own decoder requires;
    /// malformed frames return empty (and are skipped). Input that is not a frame at all is
    /// returned unchanged (bare-payload mode).
    /// </summary>
    private static byte[] ExtractCodecPayload(byte[] frame, int offset, int count)
    {
        if (count < 0 || offset + count > frame.Length)
        {
            return Array.Empty<byte>();
        }
        // A voice frame must be at least `strLen + 16 + 261` bytes; `em[16..]` is the 261-byte
        // em body. The smallest real strLen is 37 (33-char node + NUL + 4), so require enough bytes.
        if (count >= 4 + 261)
        {
            ushort count16 = (ushort)(frame[offset] | (frame[offset + 1] << 8));
            int strLen = frame[offset + 2] | (frame[offset + 3] << 8);
            int emAt = offset + strLen;
            int bodyAt = emAt + 16;                 // start of the 261-byte em body
            int payloadStart = offset + strLen + 21; // == bodyAt + 5
            bool looksLikeFrame =
                count16 == 1 &&
                strLen >= 5 && emAt + 21 <= frame.Length &&
                frame[emAt] == 0x10 && frame[emAt + 1] == 0x04;
            if (looksLikeFrame)
            {
                int esize = frame[emAt + 2] | (frame[emAt + 3] << 8) | (frame[emAt + 4] << 16);
                // The player requires the em body to be exactly 261 bytes (esize - 11 == 261).
                if (esize - 11 != 261 || bodyAt + 261 > frame.Length)
                    return Array.Empty<byte>();      // malformed: skip rather than mis-slice
                byte[] payload = new byte[frame.Length - payloadStart];
                Array.Copy(frame, payloadStart, payload, 0, payload.Length);
                return payload;
            }
        }
        // Bare-payload mode: the caller already handed us the codec bytes.
        byte[] raw = new byte[count];
        Array.Copy(frame, offset, raw, 0, count);
        return raw;
    }

    private static FileStream OpenWav(string path)
    {
        var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        var bw = new BinaryWriter(fs);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(0); // size placeholder
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        bw.Write(16);
        bw.Write((ushort)1);
        bw.Write((ushort)1);
        bw.Write(8000);
        bw.Write(16000);
        bw.Write((ushort)2);
        bw.Write((ushort)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(0); // size placeholder
        bw.Flush();
        return fs;
    }

    private static void FinalizeWav(FileStream fs, BinaryWriter bw)
    {
        long dataLen = fs.Position - 44;
        fs.Position = 4; bw.Write((uint)(dataLen + 36));
        fs.Position = 40; bw.Write((uint)dataLen);
        bw.Flush();
    }

    private static bool ReadExact(Stream s, byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buffer, read, count - read);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    private static byte[] HexToBytes(string s)
    {
        var b = new byte[s.Length / 2];
        for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
        return b;
    }


}

