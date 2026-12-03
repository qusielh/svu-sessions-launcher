# Architecture

This document explains how the launcher is put together: which process owns what, how the
windows and web pages talk to each other, where data lives, and how a sign-in becomes a live
session. It is the starting point for reviewers.

- [code-map.md](code-map.md) maps every folder and file.
- [window-transitions.md](window-transitions.md) explains the dissolve system in depth.
- [security-privacy.md](security-privacy.md) covers credentials, logging, and transport limits.
- [legacy-launcher.md](legacy-launcher.md) explains what failed in the 2017 client.

## Shape of the app

The launcher is deliberately small at the process level:

- **One WPF process** (`SvuSessionsLauncher.exe`, .NET 10, x64). It owns all windows, the
  WebView2 controls, the SOAP client, the recording downloader, and the in-process Linktivity
  session client.
- **WebView2 for presentation.** The sign-in, studio, and chat surfaces are local HTML/CSS/JS
  pages hosted inside WPF. The web pages render and collect input; C# remains the source of
  truth for state, validation, and network work.
- **One 32-bit helper process** (`SvuVoiceHelper.exe`). Windows ships the TrueSpeech codec only
  as a 32-bit ACM codec, so the 64-bit launcher cannot decode tutor audio in-process. The helper
  decodes and plays that one stream. It never opens a capture device.
- **No bundled Java, no vendor applet, no child browser.** The old client started a Java 6
  runtime and a WebDemo applet to join a session; a measured cold join took about 21 seconds from
  the Launch click to the meeting window. This build speaks the same Linktivity protocol directly
  from C#, so the join is a network operation rather than a runtime start.

The result is three process types at most: the launcher, WebView2's browser/renderer processes
(managed by the WebView2 runtime), and the optional voice helper.

## Startup and the login loop

`App.xaml.cs` is the composition root.

1. **Crash visibility first.** Handlers for `DispatcherUnhandledException`,
   `AppDomain.UnhandledException`, and `TaskScheduler.UnobservedTaskException` write to the
   sanitized log before anything else can fail.
2. **Warm the browser.** `WebViewRuntime.Prewarm()` starts the shared WebView2 environment. The
   sign-in page and the later in-session loader then paint without paying a cold start on screen.
3. **Load state.** `AppSettings.Load()` reads non-secret preferences. `DpapiCredentialStore` is
   created for the optional saved password.
4. **Create the services.** `CachedWebDemoService(SoapWebDemoService)` supplies catalog and
   session data; `LinktivitySessionLauncher` opens sessions.
5. **Apply language and theme** before any window is created, so the first frame is already
   correct.
6. **Run the window loop.** `RunAppAsync()` shows sign-in (or signs in silently on the first
   prompt when auto sign-in is enabled), then the studio, then waits for sign-out or exit. A
   sign-out loops back to sign-in with the last window bounds preserved; an exit shuts down.

The loop matters because the app has no single "main window" for its whole lifetime. WPF's
`Application.MainWindow` is reassigned to the studio once it exists; otherwise show-desktop and
taskbar restore target the long-gone sign-in window.

### Sign-in

`LoginWindow` hosts `Assets/login`. `LoginViewModel` owns the fields, busy state, and error text.
The page posts `username`, `password`, `savePassword`, `autoSignIn`, `showPassword`, `signIn`,
and `language` actions; the window posts the current state back. The view-model calls
`IWebDemoService.CheckUserPasswordAsync`, then `IsUserTrainerAsync`. Tutor and host accounts are
rejected on purpose: this is a student client. The 2017 client had a host/tutor mode; the beta
blocks those accounts because the host flow has not been rebuilt, not because the feature never
existed.

On success the view-model stores the username in settings, stores the password only through
`ICredentialStore` when "remember" or auto sign-in is on, and raises `SignedIn`. `App` closes the
login window and opens the studio.

### Studio

`MainStudioWindow` hosts `Assets/studio` and keeps `MainViewModel` as the source of truth. The
window pushes a compact JSON snapshot to the page (sessions, filters, theme, language, download
rows) and receives actions back. The bridge is intentionally narrow: the page never calls
services directly.

The studio owns the downloads window state (`DownloadsViewModel`) even though the downloads UI
is part of the same page. Downloads are lazy: the first request constructs the WebForms client on
the thread pool, and the window warms the JSON projection in the background after the studio is
interactive. The drawer treats any active cascade level as busy, and Retry repeats the exact step
that failed; if the base GET never succeeded, Retry runs it again before restoring saved filters.
The page caches row nodes and skips an unchanged downloads payload, so a status tick or an
unrelated state push does not re-walk a large list.

### Session

`MainViewModel.LaunchCommand` calls `ISessionLauncher.LaunchAsync`. `LinktivitySessionLauncher`
derives the meeting host, creates a `RetryingSessionConnection` around a
`LinktivitySessionConnection`, and returns immediately. `App` then:

- creates or reuses a prewarmed `ChatWindow`,
- creates a `ViewerWindow` bound to the same connection,
- marks the studio's session lock so a second session cannot start,
- shows the chat with the dissolve transition.

The chat window is the session's owner in the practical sense: closing it closes the viewer,
releases the studio lock, and either reports an unexpected end or schedules the next chat window
to prewarm at dispatcher idle. Closing the studio closes the chat, so the app never leaves an
orphaned session behind.

The viewer is independent: it appears when the first screen-share frame arrives, hides when
sharing stops, and reappears when a new share starts. Closing it does not end the session. Every
preset is a property of the broadcast, not of the current window: Reset is the broadcast's 1:1
pixels, 1.25x/1.5x/2x multiply both axes exactly, and Max is the largest uniform scale that keeps
the broadcast ratio and fits the work area with the title bar included. The window is sized to
the scaled frame plus the measured chrome; a fixed preset that cannot fit is disabled with a
localized tooltip, Max stays available, and Reset falls back to the Max scale when even 1:1 cannot
fit. Both scrollbars are `Disabled` and no mode pans or scrolls. A manual resize switches to fit
mode: the image fills the viewport with `Uniform` stretch, letterboxes when the window ratio
differs, and clears the preset; the next preset applies the broadcast factor again. The
`_applyingPreset` guard keeps the viewer's own size change from being mistaken for a manual
resize. `MeasureChrome` returns zero until both the window and the content grid are measured,
because an unmeasured grid makes the whole window look like chrome. The viewer chrome strings
resolve through `Loc` and refresh on `Loc.LanguageChanged` without reopening a live share; the
caption stays LTR so the window controls keep their side.

## UI surfaces and the bridge

All three web surfaces follow the same pattern:

| Surface | Page | C# owner | Direction |
| --- | --- | --- | --- |
| Sign-in | `Assets/login` | `LoginWindow` + `LoginViewModel` | state down, input actions up |
| Studio | `Assets/studio` | `MainStudioWindow` + `MainViewModel` | state down, commands up |
| Chat | `Assets/chat` | `ChatWindow` + `ISessionConnection` | session events down, chat/voice actions up |

The pages are local files loaded with `file:`. Each surface may navigate only to its own packaged
page: `LocalPageNavigation.IsPage` parses the URI, requires a `file:` scheme, and compares the
local path with that window's page path case-insensitively, ignoring the theme/language query.
Every other navigation is cancelled. The chat page hands validated `http`/`https` links to the
default browser and marks every new-window request handled; the sign-in and studio windows cancel
new windows. None of the surfaces enable DevTools or the default context menu in Release.

The studio bridge is deliberately batched. View-model changes mark a dirty flag; a short
dispatcher timer coalesces pushes, and the sessions payload carries a revision number so the
page can skip unchanged lists. This keeps rapid filter changes from flooding the WebView.

The chat page follows the same language push, with two direction rules. Chrome flips with the
window's `FlowDirection` and the page's `dir`; message text stays right-aligned in Arabic. `Loc`
appends a trailing RLM (U+200F) to Arabic strings that end in a terminal-neutral character, so the
mark stays at the RTL reading end even inside an LTR container. `Loc.IsTerminalNeutral` covers
every punctuation, symbol, separator, and format category (not only ASCII punctuation), and the
localization harness also scans shipped `.cs`, `.js`, `.html`, `.xaml`, and `.iss` literals for
Arabic strings outside the table. The composer direction comes from the UI language, not
`dir="auto"`, so an empty Arabic input starts on the right before the first character is typed.
The input and Send button share an explicit 32 px one-line height with a 20 px line box, because
Cairo and Rubik have different font metrics. WPF `FlowDirection` already mirrors margins, so the
caption keeps flow-relative margins instead of swapping them by hand.

Usernames follow the script stack too. `.meta .name`, `.member .m-name`, and `.avatar` list Cairo
first with its Arabic-only range and Rubik next, so an English username resolves to Rubik and an
Arabic name to Cairo; `.meta .name` keeps weight 600. The old language-family override made the
same English username look lighter in Arabic mode (F-034, superseded by F-048/ADR-030).

The native chrome uses the same script rule. `Assets/Fonts/SVU Script.CompositeFont` maps the
Arabic ranges to `./#Cairo` and every other character to `./#Rubik`; `ScriptFont.Create` loads it
from the bundled font directory, and `ThemeManager.ApplyFont()` publishes that one family to
`Font.App` at startup. It is not swapped by the UI language and there is no `LanguageChanged`
subscription. WPF resolves the map per character, so a mixed native string splits at the same
boundary as the pages, and Bold/SemiBold resolve to the real Cairo/Rubik files. If the composite
is missing, a system Rubik/Segoe UI stack keeps one face per string. Every native window root
that draws text sets `Font.App`; the viewer scale labels inherit it rather than the system font.
The Arabic range list is duplicated in the composite and the three CSS files; change both
together.

The appearance drawer shows
twelve presets in four fixed columns (three full rows) and rebuilds the localized light/dark labels
when the language changes; the expansion link reveals the rest, which is 28 entries with
`forest-dark` appended last.

The chat bubble alignment uses one RTL rule for both variants. `.msg.out .bubble-wrap` must not
declare its own cross-axis alignment: it outranks `html[dir="rtl"] .bubble-wrap`, and the self
bubble then sits away from its avatar while incoming bubbles stay against theirs. The RTL selector
covers `.bubble-wrap` and `.msg.out .bubble-wrap` together.

User-visible text that survives its producing action is state, not a rendering: a status, error,
summary, row note, window title, caption, tooltip, or update sentence is stored as a localization
key plus arguments and resolved on read, or re-raised on `Loc.LanguageChanged`. The surface raises
the message and its `Has*`/`Show*` flag together, and clearing the text clears the key. Literal
data (paths, usernames, course codes, dates, filenames) stays byte-identical. `LoginViewModel` and
`DownloadRow` are the reference implementations; `DownloadsViewModel.OnLanguageChanged` walks the
live rows because a row outlives the page that rendered it.

## Services

### WebDemo (SOAP)

`IWebDemoService` is the contract the UI sees. The live implementation,
`SoapWebDemoService`, speaks the university's RPC/encoded SOAP 1.1 endpoint over HTTPS. It builds
small XML envelopes, parses the encoded arrays, and maps faults to `WebDemoServiceException`.
Credentials are held in memory only for the authenticated session.

`CachedWebDemoService` wraps it with a local catalog cache. Programmes and courses load from
memory, then `%LOCALAPPDATA%\SVU Sessions Launcher\catalog.json`, then the service. A background
refresh updates the file; a single-programme prefetch warms courses without hammering the server.
Sessions, today's sessions, trainer checks, and diagnostics always go to the live service.

### Update check and install

`UpdateChecker` reads the public GitHub releases feed once per process, after the studio is
visible. It sends no token and no account data, uses an 8-second timeout, includes prereleases,
skips drafts, and compares semantic tags with the assembly's informational version. The newest
release becomes a dismissible banner. The checker also selects that release's x64 setup and
`SHA256SUMS.txt`, rejecting unsafe names, wrong-host or mismatched URLs, and setups above
100 MiB; a release without both valid assets can only open its release page.

An installed copy (the running folder matches the per-user uninstall key) downloads the setup in
the background into `%LOCALAPPDATA%\SVU Sessions Launcher\updates\<tag>\`. `UpdateDownloader`
streams it to a `.part` file, enforces the feed size and the cap, checks the published SHA256,
and renames only after every check passes; a matching file is reused. The banner reports
progress, then offers "Restart and update". `UpdateInstaller` re-checks the digest and the
updates-root path, starts setup with `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART
/CLOSEAPPLICATIONS /RELAUNCH=1`, and the app exits; the installer's `ShouldRelaunch` starts the
new build after a silent install. A portable copy keeps the release-page link. Every failure is
silent or shown as Retry; the running build is never modified in place.

### Settings, credentials, paths

- `AppSettings` persists language, theme, filter picks, endpoints, download preferences, and the
  remembered username. It never stores a password. The language is written whenever the user
  picks one; at startup an empty or unsupported saved code is replaced by the effective `Loc`
  language, so the file and the visible language cannot disagree.
- `DpapiCredentialStore` encrypts the saved password with Windows DPAPI, current-user scope, and
  app-specific entropy. The blob is a base64 map keyed by username.
- `AppPaths` is the only place that composes file paths. Roaming data (settings, log, diagnostic
  dumps) and local data (catalog, credentials) are separated, and a legacy catalog is copied once.

### Downloads

`SvuDownloadClient` drives the university's public WebForms recordings page
(`http://sessions.svuonline.org/new/`). It keeps the page's hidden fields and cookies, posts the
dropdown cascade (term → programme → course → tutor → class), parses the result rows, and
streams chosen files with HTTP Range resume and bounded retries.

`DownloadsViewModel` serializes the cascade so two postbacks cannot interleave, preserves a term
the user picks while the initial page is still loading, and restores saved filters once the list
is ready. It persists the filter chain from every user pick, not on window close: an upstream pick
clears the deeper saved values first, the replay itself is suppressed, and a validated restore
writes the chain back only when the pass did not fail, so a failed cascade keeps the deeper picks
for Retry. It also owns the download queue, per-row status, cancellation, and file naming.

A class grid is not a list of downloadable files. The page shows a session whether or not a
recording exists, and file links appear only after the row is selected. After a grid loads,
`DownloadsViewModel` selects each row in order and keeps only rows with at least one `.lrec`.
The pass is deliberately invisible: the drawer shows only its normal loading spinner and
`download.loading`, with no per-row or per-class progress text, so the extra requests look like
ordinary list loading.

A single class is checked sequentially because one WebForms client owns one view state. The
all-classes path uses at most three `SvuDownloadClient` sessions (`AvailabilityWorkers = 3`).
Worker 0 drives one prepared client owned by the view model; it replays the already-chosen term,
programme, course, and tutor only when there is no fresh client for the same chain. The prepared
client is reused for complete passes within ten minutes, behind a semaphore, and is discarded
after a failure or a cancellation. Helpers open their own client only when the work pays for the
replay: eagerly on a cold pass with three or more classes, eagerly at ten or more classes, and
otherwise when six uncached rows have been discovered. A finished pass cancels a helper that is
still replaying its cascade. Class discovery is claimed once; any worker may then steal an
individual row. A stolen row is mapped by `SvuSession.CacheKey` in the worker's latest grid, never
by an index another client saw. Results are stored per class and merged in class order, then
archive order, not completion order, so the list does not jump while workers finish. The first
failure fails the whole pass instead of showing a partial list that looks like "no recordings";
Retry repeats it with a fresh client, cancellation reaches every worker, and the final collection
update stays on the UI thread. The burst is bounded at three concurrent class requests. The
absolute links from that pass are kept on the row and used directly, so starting a download does
not post back again and cannot race the form state.

`AvailabilityCache` adds a persistent layer above that pass. It stores the last answer per session
in `%LOCALAPPDATA%\SVU Sessions Launcher\availability.json`, keyed by the filter fields plus class
order and date (U+001F separator), never by row index. A positive answer lasts 12 hours and a
negative answer 15 minutes; a corrupt file is a cold cache. Only a complete pass is written, so a
failure or cancellation cannot leave a partial set that looks complete. The class grids still run
on every pass, so a newly scheduled session is discovered; the cache skips the per-row postback.
A cached link that the archive has purged fails through the normal 404 path. The prepared client
is a convenience with a ten-minute guard, not a claim that the archive's own session lasts that
long; the expiry is unmeasured, which is why the window is short and a failure discards it.

The first Downloads click used to pay four costs on the UI thread: client construction (42-61 ms),
the first JSON projection (50-55 ms), per-row document queries (74-108 ms for 450 rows), and
full-row layout (185-205 ms). The client is now built lazily on the thread pool, the projection is
warmed after the first state push, the page caches row nodes, an unchanged payload/language skips
the drawer walk, and `.dl-row` uses `content-visibility: auto` with an intrinsic size. The live
click returned in 23.1 ms and the filters were visible at 38.8 ms; the cold archive pass that
follows is shown by the normal loading state.

A lone selected session with one recording keeps the friendly name in the chosen root. Every
other case writes into `<root>\<Course>\<Class>\<Order>\`: one class with several sessions,
several classes, and one session with several recordings all use the same hierarchy. The session
folder keeps the archive's own file names, with a collision suffix; empty course, class, or
session parts fall back to `Sessions`/`Session`. Progress is aggregated across the bundle, and one
failed file does not discard the others: the row reports the saved count and the first failure.
The file count appears in the status column before download, including the Arabic dual and plural
forms. Row notes, the finished summary, and the drawer error and status are key-backed: a literal
path or engine message stays literal, while a produced sentence keeps its key and arguments and
re-resolves after a language switch. The summary key is cleared when the summary is cleared, so a
stale sentence cannot return.

### Logging

`Log` writes a single rotating file under `%APPDATA%`. Every line is sanitized first: URL query
strings and fragments are stripped, password-shaped assignments and XML password elements are
masked, and values registered with `Log.RegisterSensitive` (the account and password, registered
before the service call) are replaced exactly. The log is a support tool, not an audit trail, and
it is capped at 1 MB with one previous file. Startup also deletes the retired Java engine's
`session-debug.log` and any app log carrying its `engine: 4:` marker. `BuildIdentity` then writes
one `build:` line naming the version, source revision, file version, process id, architecture,
install flavour, runtime, OS, and a profile-redacted executable path. Session diagnostics add
attempt boundaries, route and steady-state timeout state, per-connection voice frame counts with
first/last time and helper health; chat diagnostics are counts-only and never store the text.

## Session internals

The session stack is layered so the UI never sees vendor wire types:

```text
ChatWindow / ViewerWindow
        │  ISessionConnection (JSON events, viewport frames)
        ▼
RetryingSessionConnection     retries, synthetic retrying/joinFailed events
        │
        ▼
LinktivitySessionConnection   adapts engine events to UI JSON
        │
        ▼
SessionEngine                 join, roster, chat, voice, viewport
        │
        ├── Messages / Message / LinkConnection   vendor frames and TCP transport
        └── ViewportProtocol                      screen-share command stream
```

`LinktivitySessionLauncher` chooses the meeting host from the student URL when it looks like
`classN.svuonline.org`, otherwise from the session's zero-based server number. It always uses
port 443 and the vendor's fixed route handshake. The vendor calls that handshake "SSL", but it is
not TLS: no certificate is validated and no cipher is negotiated. The limitation is
documented in [security-privacy.md](security-privacy.md) because it cannot be fixed without
changing the university's session service.

`RetryingSessionConnection` is the resilience layer. It opens an attempt, waits for the engine's
`hello` (the page's join signal), and retries a fixed number of times with a per-attempt timeout.
The UI sees one stable connection throughout, so the chat window opens immediately and keeps its
loader up while attempts run. It emits `retrying` and `joinFailed` events for the page. `Kill` is
terminal through `Dispose`, so a close between attempts cannot be followed by another join.

A connection has one stop path. `LinkConnection.Kill` clears the receive loop, aborts the socket,
and releases a join blocked in `WaitForRoute`; `Dispose` is an alias for `Kill`. The route event is
not disposed, because the receive thread can still set it while it unwinds. Socket writes, the
fixed handshake, and the route read are bounded at 10 seconds, so a peer that accepts TCP and
stays silent fails the join instead of holding the thread. Once a route is negotiated, the receive
timeout is lifted and TCP keepalive owns steady-state liveness (30 seconds idle, 5-second probe
interval, 3 probes): an idle class can be quiet for minutes without being mistaken for a dead
link. A vendor route change closes the old socket before the new one is opened and re-arms the
handshake bound.

TCP keepalive is not enough for the vendor: the server also closes a socket after about 98 seconds
of application-level silence. `SessionEngine` therefore sends the vendor HEART_BEAT (control 6,
request 4002) every 30 seconds after the join burst, and stops the timer in `Dispose`. The
`Join(..., heartbeatMs)` parameter is the test seam. A failed heartbeat write is skipped; the
receive thread still owns `ConnectionLost`, so the heartbeat cannot mask a real socket failure.

A transport failure and a recoverable operation failure are separate signals.
`SessionEngine.Failed` still carries viewport, chat, and dispatch errors that must not end a room.
`SessionEngine.ConnectionLost` means the socket is finished: after `hello`,
`LinktivitySessionConnection` raises `Exited` once so the retry wrapper can rejoin; before `hello`,
it fails the attempt through the existing join path.

`LinktivitySessionConnection` translates engine events into the JSON shapes the chat page
consumes (`hello`, `peers`, `chat`, `chatBatch`, `sharing`, `retrying`, `joinFailed`). The host
adds its own `language` message with the `chat.*` table before any queued engine line, so the page
is localized before the first message renders. Archive lines are buffered until
`SessionEngine.ChatArchiveCompleted` fires, then posted as `chatBatch` messages of at most 500
lines so a large history does not cost one dispatcher round-trip and one web message per line.
Live lines carry `archive = false`; the page uses the flag to skip the history entry animation.
Chat timestamps are normalized by `Linktivity/ChatTimestamp.cs` before either path: the vendor's
Java `Date.toString()` is converted to viewer-local time when a recognized fixed offset fits the
receipt/archive-load bound (plus five minutes of clock skew), otherwise the sender's wall clock is
kept as a floating ISO-8601 value; an unrecognized stamp becomes an empty `ts`. Ambiguous zone
abbreviations keep the wall clock. The page renders no time when `ts` is empty, so it never
substitutes the current clock.
It also owns voice playback through `VoicePlayback`, which launches and
feeds the x86 helper.

### Voice

The tutor voice stream is DSP Group TrueSpeech. The helper extracts each 256-byte payload,
decodes it with the OS ACM codec, and plays it through `waveOut`. Mute and volume are applied to
the helper's own Core Audio session, so they affect only the tutor's audio. The slider runs from
0 to 300%; the session volume stops at 100%, so the helper applies software gain above that and
keeps the session level at 1.0.

More than one peer can send voice at the same time. The receive path used to forward every sender
into the one real-time player; the 2026-12-03 capture showed two senders delivering 3,130 frames
(about 751 s of audio) in a 470 s join, which overflowed the queue. `LinktivitySessionConnection`
now resolves each frame's sender against the roster role and runs `VoicePriorityPolicy` before
`VoicePlayback.Submit`. A `Host` frame is always accepted; while the host has spoken within
2222 ms, non-host frames are suppressed; when the host is silent, one non-host may hold a turn;
when the host resumes, queued non-host audio is flushed. If no host is in the roster, the policy
accepts every stream and the first host frame flushes the degraded period. The policy is a pure
class so the console harness can drive it without a socket or device.

The playback queue caps at 24 frames (about 5.8 s of audio backlog), down from 64 (about 15 s).
The cap is a burst ceiling, not the normal playout delay: the helper keeps four decoded frames of
240 ms each, so the device ring is about 960 ms and one frame in flight plus the ring stays inside
the provisional 1,500 ms latency target. The cap absorbs the measured 2.6 s one-second burst;
a longer stall is still dropped oldest-first. The helper reports starvation
(`wave out: starved`), prepare/write/unprepare failures, decoder failures and ACM reopens, and a
close summary; `--stress` exercises the device path without a session, and `--stress --gc` adds a
forced compacting collection about once per second. All four `WAVEHDR` structures live in one
pinned blittable array because WinMM keeps the pointer until a buffer completes; a movable managed
header can be lost by a compacting GC and then all four buffers stay queued forever (ADR-043).

The member list shows three peer voice states: no voice capability (slashed microphone), voice
available but idle (speaker), and talking (accent microphone for 2222 ms after the last inbound
voice frame). This matches the vendor's `voice_chat.gif`/`micapplet.gif`/`spacer.gif` set. The
idle state comes from roster field 49 position 2, a static capability bit; it does not mean the
microphone is open. The server's 2001/2002/3009 control frames never paint a remote peer's icon,
and a remote mute is not broadcast, so the client records the voice-control lifecycle separately
and does not claim a live microphone it cannot observe (ADR-036). Suppressed non-host frames still
mark the sender as talking, so the student icon can light while the frame is intentionally not
played; the indicator remains arrival-based until a playback-driven indicator exists (R-10).

The launcher never opens a microphone. The 2017 client had student mute and tutor force-mute, but
starting a broadcast switched every student microphone on by default, and the student audio path
stuttered and produced noise that turned the tutor's voice into gibberish for the whole room.
Mid-session joins and rejoins triggered it; it was not room echo. The beta keeps capture off by
default while audio transfer and sharing are split and the university's backend behavior is
understood. The status bar says the microphone is muted, and `SendVoiceMuteAsync` exists for
protocol completeness rather than student capture.

## Window behaviour

`WindowAnimator` is the single entry point for minimize, maximize, restore, open, and close
transitions. It freezes the current pixels, applies the new window state in one step underneath,
and dissolves the frozen frame out. Nothing animates geometry, so WebView2 resizes exactly once
per command and the content never reflows mid-transition. The full rationale, timings, and
fallback paths are in [window-transitions.md](window-transitions.md).

`WindowResizer` provides edge and corner hit-testing for the borderless windows. The page grip
message is asynchronous, so the host starts the native loop only while the physical primary
button is still down and a background watchdog posts `WM_CANCELMODE` if the release is lost
between the check and the loop's mouse capture. A click therefore does nothing; only a held drag
resizes. The caption bars of the studio and viewer, and the chat caption, are forced LTR so the
minimize, maximize, and close controls stay on the right in Arabic as well as English.

`WindowSizing` keeps each window's design size inside the primary work area. WPF sizes windows in
device-independent units, so a 980x660 window needs 1960x1320 physical pixels at 200%; the helper
shrinks a window that would not fit, never below its declared minimum, before the window computes
its reveal target. The pages are measured at the resulting client sizes during release
verification.

`LayeredOverlay` and `WindowSnapshot` implement the frozen frame.
`WindowActivation` restores foreground behaviour after minimize/restore.

## Failure handling

The app prefers a visible, honest state over a silent failure:

- Network and service faults become friendly status text with a Retry action; technical detail
  goes to the sanitized log.
- Session joins retry without tearing down the chat window. A post-join transport failure ends the
  attempt once so the wrapper can rejoin; a recoverable viewport or dispatch error does not.
- Downloads keep per-row state (`Queued`, `Downloading`, `Done`, `Failed`, `Cancelled`) and can
  retry the exact filter step that failed.
- Async commands catch and log; closing an already-closing window is a no-op.
- Raw SOAP replies are captured only during an explicit Diagnostics run, never during normal
  browsing.

## Design constraints

- **Smoothness is the priority.** Transitions are opacity-only; geometry changes happen once.
- **One source of truth.** C# view-models own state; pages render and report input.
- **Local-first layout.** Shared column tracks and one font stack keep English and Arabic rows
  aligned; see `Assets/shared/window-resize.js` and the `--dl-*` variables in `studio.css`.
- **Least surprise.** No silent installs, no background services, no telemetry, no hidden
  network calls. The only outbound connections are the ones a user action requires.
