# Known issues in 3.0.0-beta.2

This page lists the confirmed problems in the current public beta, `3.0.0-beta.2`. It is updated
when a defect is confirmed or fixed. A fix on the development line is not shipped until a new
release is published; the download links stay on the
[releases page](https://github.com/qusielh/svu-sessions-launcher/releases/latest). The release-time
record is in [3.0.0-beta.2-details.md](releases/3.0.0-beta.2-details.md).

Beta.3 is not scheduled. The maintainer is waiting for a live class to confirm the tutor-audio
fix before tagging it.

## Tutor audio can lose the end of a burst

**What happens.** In some classes a short part of the tutor's speech is cut off when the
university's server sends a burst of audio. The sound device is healthy; the client writes the
burst to the playback helper faster than the helper can play it, so the end of the burst is
dropped.

**Workaround.** Leave the session and join again. Audio has returned after a rejoin in testing.

**Status.** The fix is on the development line: the client now paces the burst and keeps a
16-frame buffer, the same total as the 2017 client. It is not in this download. A live class must
confirm it before the next beta.

## A microphone icon can stay lit

**What happens.** A student's microphone icon can stay lit after they stop speaking or mute. The
launcher never opens a capture device and never sends student audio; the icon is a display bug in
this beta.

**Workaround.** None is needed. The icon does not mean the microphone is open or that the student
is being heard.

**Status.** The fix is on the development line and is not in this download.

## Archived chat times can be off

**What happens.** In a recording of an older session, a message time can show the sender's clock
instead of the real local time when the sender's time-zone token is wrong. In the recorded
sample the difference was about two hours. Message text, order, and the live session are not
affected.

**Workaround.** Treat the archived time as approximate. The fix on the development line uses the
archive's own absolute time instead of the sender's token.

**Status.** The fix is on the development line and is not in this download. A live read of a
rewritten archive is still pending.

## Question marks can replace chat text

**What happens.** One report described `?` characters replacing part of a chat message. The cause
is not confirmed; it may be in the university's message encoding rather than the client.

**Workaround.** None known. Beta.2 writes a counts-only diagnostic when it replaces text; the
diagnostic does not contain the message.

**Status.** Open. If it happens, open an issue with the log and the launcher version. Do not post
the message text if it is private.

## Volume above 100% after a rejoin

**What happens.** Whether a volume setting above 100% is restored after a reconnect is still
being checked. If it resets, set the slider again.

**Status.** Open live check, not a confirmed defect.

## Confirmed after beta.2 shipped

These checks passed after the release and did not change the published files:

- **Rejoining after a drop returns audio.** A forced drop and rejoin re-announced voice and the
  server resumed the stream.
- **Archive times with a correct zone token convert correctly.** The maintainer confirmed the
  rendered EET lines; the residual wrong-token case is the archived-time issue above.
- **The in-place update works.** Beta.1 downloaded beta.2, matched the published SHA256, and
  restarted into it.

## Not in this beta

- Tutor and host mode. The app is for student accounts and rejects tutor/host accounts.
- Student voice, notifications, and private messages.
- A modern audio codec; tutor voice still uses the university's TrueSpeech stream.
- Playback or conversion of `.lrec` recordings. The app downloads them as files and does not open
  them.

## Reporting a problem

Open an issue in the [issue tracker](https://github.com/qusielh/svu-sessions-launcher/issues)
with the launcher version, what you did, and what you expected. A log helps. The log is sanitized
for credentials but still contains hostnames, session ids, and error text, so read it before
posting and remove anything you do not want public.

Do not post passwords, raw logs with personal data, or screenshots with other students' names.
Report a security problem through the repository's private vulnerability reporting channel
instead of a public issue. Do not include personal contact details.
