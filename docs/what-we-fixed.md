# What was broken, and what changed

This page is the short version of the rebuild: what students actually put up with in the 2017
launcher, why it happened, and what the new client does instead. The measured detail is in
[legacy-launcher.md](legacy-launcher.md).

The rebuild started from the compiled client and its installer. There was no source, build script,
or protocol documentation in the package, so the new client is an independent implementation
around the same university services and Linktivity protocol.

## The old launcher

| What students saw | What they did about it | Why it happened | What the new client does |
| --- | --- | --- | --- |
| A cold join took about **21 seconds**, with no progress. | Clicked Launch again, arrived late, or gave up and watched the recording later. | The launcher unpacked a bundled Java 6 runtime and started a WebDemo applet. VB6 had no progress channel back from it. | Speaks Linktivity in-process. About **0.2 s** on a fast path and **6–8 s** on a slower one, with a visible connecting state. |
| Every window had a fixed size, and the viewer had no zoom. | Lowered the Windows display resolution or used Magnifier. Both affect the whole desktop. | Fixed pixel layouts; the applet assumed the same fixed area. | Resizable studio and chat, per-monitor DPI, and a viewer with Reset/1.25x/1.5x/2x/Max that scales only the share, never scrolls, and disables a preset that cannot fit. |
| Starting a broadcast switched every student microphone on. The student audio path could turn the tutor's voice into gibberish for the whole room. | Tutors re-muted students constantly. Students rejoined or gave up on audio. | The applet reset the room's microphone state on broadcast start, and its capture path was unstable. | The microphone is never opened. Tutor audio is decoded by the x86 helper; mute and 0–300% volume act on that audio session only. |
| A quiet tutor could not be raised past 100%. | Headphones or a third-party booster. | The applet slider and the Windows mixer both stopped at 100%. | The in-app slider reaches 300% on the tutor's session without changing the system volume. |
| A recording meant a browser, a second sign-in, and term → programme → course → tutor → class. | Left the app and repeated the search in the university portal. | The old client never implemented the recordings page workflow. | Downloads are in the app: the same cascade, then queue, progress, cancel, retry, and Range-resume. Filter picks are remembered. |
| Arabic text clipped, and mixed-direction lines rendered in the wrong order. | No fix inside the app; switched to English or read around the clipping. | VB6 had weak Unicode and bidi support, and the layout used fixed left-to-right positions. | RTL-first HTML/CSS, Cairo for Arabic, shared column tracks, and an RLM after terminal punctuation so marks stay at the reading end. |
| A network drop ended the session with little explanation. | Closed everything and joined again, paying the cold join twice. | The applet owned the socket, and the launcher had no retry state machine. | A bounded retry loop keeps the chat open, disables the composer, shows "Reconnecting…", then offers Retry. |
| Errors were raw transport text or nothing at all. | Retried blindly or gave up. | SOAP faults surfaced directly, with no mapping to a user action and no consistent log. | Known error keys, friendly text, and a sanitized log. Retry repeats the failed step. |
| "Remember password" stored the secret in the registry with obfuscation. | Reused passwords; the stored value was still recoverable. | The design treated obfuscation as protection. | Windows DPAPI in current-user scope with app-specific entropy, stored under `%LOCALAPPDATA%`. Only the username stays in settings. |
| One fixed bright theme. | Lived with it. | VB6 forms used fixed colours and bitmaps. | Light and dark themes, accent presets, and live updates in open windows. |

## Problems found before this release

These came up while testing the rebuild, not from the old client. They are listed because they
were real and the fixes are in this build.

- **Idle sessions dropped at about 98 seconds.** The vendor closes a socket after
  application-level silence, and TCP keepalive does not refresh it. `SessionEngine` now sends the
  vendor heartbeat every 30 seconds and stops it on dispose.
- **The first Downloads click stalled.** Constructing the WebForms client, projecting the data,
  querying every row, and laying out the full table all ran on the UI thread. The client is now
  built lazily on the thread pool, the projection is warmed after the studio is ready, row nodes
  are cached, and off-screen rows skip layout.
- **Every availability pass repeated every postback.** The archive has no bulk endpoint; it needs
  one postback per session. Answers are now cached locally for 12 hours when positive and 15
  minutes when negative, and only a complete pass is saved.
- **Arabic punctuation jumped to the wrong end.** Terminal-neutral characters in an LTR container
  lost their reading position. Arabic strings now get a trailing RLM at the localization boundary,
  and a source-literal guard covers strings outside the table.
- **English usernames looked lighter in Arabic.** They inherited Cairo in Arabic mode. Usernames
  now keep weight 600 and follow the script stack, so an English name uses Rubik and an Arabic name
  uses Cairo.
- **The native window text changed face with the language.** Labels such as `2x` and the chat
  caption used Cairo in Arabic mode and Rubik in English mode. The native chrome now uses a
  composite font that resolves each character by script, so the same label keeps its face across
  a switch.
- **The theme drawer left a one-tile orphan row** and kept stale light/dark labels after a language
  switch. It now shows twelve presets in four fixed columns and rebuilds the labels live.
- **Tutor audio dropped short blocks in long sessions.** The helper queued each 30 ms TrueSpeech
  block on its own, so the four-buffer device ring was 120 ms instead of the intended 960 ms. A
  41-minute live class dropped 1,000 blocks (about 30 seconds of PCM) without a reported gap.
  Live playback now batches one 240 ms frame per buffer; the stress check reports no starvation
  with and without forced garbage collections.
- **Tutor audio could wedge after a garbage collection.** WinMM keeps a `WAVEHDR` pointer until
  the buffer completes. A compacting GC could move a managed header, lose `WHDR_DONE`, and leave
  all four buffers queued forever with no error. All four headers now live in one pinned blittable
  array, and the waveOut calls take `IntPtr`. `SvuVoiceHelper --stress 60 --gc` reports no
  starvation or prepare/write failures while forcing about one compacting collection per second.
- **Two students talking at once overflowed the tutor audio.** The 64-frame queue filled and
  dropped 1,536 frames in one 470-second session. The player now gives the host priority: host
  frames always play, a non-host stream is held while the host speaks, one non-host may hold a
  turn while the host is silent, and queued non-host audio is flushed when the host resumes. The
  cap is 24 frames (about 5.8 seconds), a burst ceiling rather than normal latency. A 35-minute
  live session with two student senders confirmed 40 suppressed non-host frames, no starvation
  after the first block, and no permanent queue wedge; the drops that did occur followed upstream
  traffic gaps.
- **Chat times could jump an hour.** The vendor stamp is a Java `Date.toString()`; the wall clock
  is the recorded time, but the zone token is sometimes wrong. Applying `EST` to a local
  `21:54:12 EST` moved it to the next morning, while ignoring a genuine `EET` left `21:01:31` an
  hour early. A recognized fixed offset is now applied only when the converted local time is not
  later than the archive load plus five minutes; otherwise the sender's wall clock is kept.
  Ambiguous abbreviations keep the wall clock, and a missing or malformed stamp renders no time.
- **A slow schedule load could show today's sessions as the term.** The loader fell back to
  another option to keep something on screen, so a timeout could present a handful of rows as the
  complete term. It now fails the selected load with Retry; a short list that looks complete is
  worse than an explicit error.
- **The same session row changed height between Arabic and English.** An Arabic-only weight rule
  made the tutor and date lines bolder and two pixels taller, and the longer localized date ate
  the fixed gap before the status badge. Both scripts now keep weight 400, and the date is
  end-aligned so the date-to-status gap stays constant.
- **The first window hard-cut, and the chat prewarm could stutter.** The studio and sign-in now
  use the same dissolve as every later transition. The hidden chat prewarm starts after the studio
  paints, so two WebView surfaces never paint for the first time together.
- **A released click could latch a resize.** The resize grip now starts the native resize loop
  only while the physical primary button is still down, and a release watchdog cancels the loop
  if the button-up is lost.

## What was kept

The university's WebDemo SOAP service, the recordings page, the Linktivity wire protocol, and the
TrueSpeech voice stream are unchanged. The vendor's servers still see a normal student client.
Those services also carry limits the client cannot fix: Linktivity is not TLS, the recordings page
is plain HTTP, and TrueSpeech is old and 32-bit.
