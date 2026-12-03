using System;

namespace SvuSessionsLauncher.Linktivity;

/// <summary>
/// The policy verdict for one inbound voice frame.
/// <para><see cref="Accept"/> says whether the frame may enter the playback queue.
/// <see cref="Flush"/> asks the caller to discard audio already queued before submitting
/// this frame.</para>
/// </summary>
public readonly record struct VoicePriorityDecision(bool Accept, bool Flush);

/// <summary>
/// Decides which inbound voice streams may reach the single-stream player.
///
/// <para>The session carries one voice endpoint per sender, and the server may relay several
/// at once (the 2026-12-03 capture had two: the tutor and a student whose microphone was left
/// open). The player decodes every frame into one 8 kHz mono device and its queue keeps roughly
/// six seconds, so two continuous senders deliver more audio than the device can render, the
/// queue drops the oldest frames, and the tutor is buried under the other stream. The capture
/// showed 3,130 frames (about 751 s of audio) in a 470 s join; the queue filled 35 s in.</para>
///
/// <para>The policy keeps the tutor's stream whole. A frame from a peer whose roster role is
/// <c>Host</c> is always accepted. While the host has spoken within
/// <see cref="HostTalkWindowMs"/>, every non-host frame is dropped. When the host has been
/// silent for that window, exactly one non-host sender may hold the turn; a second non-host is
/// dropped until the first one is silent for <see cref="NonHostTurnWindowMs"/>. When the host
/// resumes after non-host audio was accepted, the policy asks for a flush so stale non-host
/// audio cannot delay the tutor.</para>
///
/// <para>If the roster has not named a host yet (<c>hostKnown == false</c>), the policy accepts
/// every stream. Filtering then could drop the tutor, and a short burst before the roster is a
/// smaller risk than losing the only voice that matters. The first host frame after that
/// degraded period raises a flush.</para>
///
/// <para>The policy is deliberately independent of sockets and audio so the same state machine
/// can be driven from the console harness with synthetic frames. It is called from the single
/// receive thread; the lock keeps it safe if a future caller reads a decision from elsewhere.</para>
/// </summary>
public sealed class VoicePriorityPolicy
{
    /// <summary>
    /// How long a host frame keeps the host "talking". This is the vendor's own mic-icon
    /// window (2222 ms), so the audio priority and the visible speaker state agree.
    /// </summary>
    public const int HostTalkWindowMs = 2222;

    /// <summary>
    /// How long a non-host speaker keeps the turn after their last frame. A pause longer than
    /// this lets another non-host speak instead of leaving the first one's slot reserved
    /// forever. 1.5 s is longer than an ordinary sentence pause and shorter than a handover.
    /// </summary>
    public const int NonHostTurnWindowMs = 1500;

    private readonly object _gate = new();
    private bool _hostHeard;
    private long _hostLastMs;
    private string _nonHost = "";
    private long _nonHostLastMs;
    private bool _nonHostHeardSinceHost;

    /// <summary>
    /// Evaluates one frame. <paramref name="nowMs"/> is a monotonic millisecond clock
    /// (<see cref="Environment.TickCount64"/> in production, a synthetic clock in the harness).
    /// </summary>
    /// <param name="sender">The frame sender's roster connection id.</param>
    /// <param name="isHost">True when the sender's roster role is <c>Host</c>.</param>
    /// <param name="hostKnown">True when the roster currently contains at least one host.</param>
    /// <returns>Whether the frame may be played, and whether queued audio must be flushed first.</returns>
    public VoicePriorityDecision Evaluate(string sender, bool isHost, bool hostKnown, long nowMs)
    {
        if (string.IsNullOrEmpty(sender))
        {
            return new VoicePriorityDecision(false, false);
        }

        lock (_gate)
        {
            if (isHost)
            {
                _hostHeard = true;
                _hostLastMs = nowMs;
                bool flush = _nonHostHeardSinceHost;
                _nonHostHeardSinceHost = false;

                // A host frame ends the non-host turn. If the host pauses again, the
                // next speaker starts a fresh turn rather than inheriting this slot.
                _nonHost = "";
                _nonHostLastMs = 0;
                return new VoicePriorityDecision(true, flush);
            }

            if (!hostKnown)
            {
                // Degraded mode: the roster has no host yet, so anything could be the
                // tutor. Keep the stream, and remember that a future host frame must
                // cut whatever this period queued.
                _nonHostHeardSinceHost = true;
                return new VoicePriorityDecision(true, false);
            }

            bool hostTalking = _hostHeard && nowMs - _hostLastMs <= HostTalkWindowMs;
            if (hostTalking)
            {
                return new VoicePriorityDecision(false, false);
            }

            if (_nonHost.Length > 0 && nowMs - _nonHostLastMs > NonHostTurnWindowMs)
            {
                _nonHost = "";
                _nonHostLastMs = 0;
            }

            if (_nonHost.Length == 0
                || string.Equals(_nonHost, sender, StringComparison.OrdinalIgnoreCase))
            {
                _nonHost = sender;
                _nonHostLastMs = nowMs;
                _nonHostHeardSinceHost = true;
                return new VoicePriorityDecision(true, false);
            }

            return new VoicePriorityDecision(false, false);
        }
    }
}
