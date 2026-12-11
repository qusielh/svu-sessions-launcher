# Code map

This is the reviewer's index to the repository. Each entry says what the file is for and when you
would open it. For the flow-level picture, read [architecture.md](architecture.md) first.

Paths in the tables for the app project are relative to `src/SvuSessionsLauncher/`. Paths outside
that project are written from the repository root.

## Reviewer's route

If you have limited time, read in this order:

1. `src/SvuSessionsLauncher/App.xaml.cs` — startup and the login → studio → session loop.
2. `src/SvuSessionsLauncher/ViewModels/MainViewModel.cs` — what the studio can do.
3. `src/SvuSessionsLauncher/Views/MainStudioWindow.xaml.cs` — the C# ↔ web bridge.
4. `src/SvuSessionsLauncher/Services/LinktivitySessionLauncher.cs` and
   `RetryingSessionConnection.cs` — how a session is opened and kept alive.
5. `src/SvuSessionsLauncher/Linktivity/SessionEngine.cs` — the in-process session client.
6. `src/SvuSessionsLauncher/ViewModels/DownloadsViewModel.cs` and
   `Services/SvuDownloadClient.cs` — the recordings workflow.
7. `src/SvuSessionsLauncher/Services/Log.cs` and `CredentialStore.cs` — the security-sensitive
   edges.
8. `docs/legacy-launcher.md` — why the rebuild exists.

## Repository root

| Path | Purpose |
| --- | --- |
| `README.md` | User-facing overview, screenshots, requirements, build, installer, and release commands. |
| `LICENSE` | MIT licence, copyright Qusie. |
| `SvuSessionsLauncher.slnx` | Solution file; contains the launcher and the voice helper. |
| `build-release.ps1` | Publishes the framework-dependent x64 build, trims it, signs the launcher/helper when configured, writes `README.txt`, adds `LICENSE`, zips it, and writes `SHA256SUMS.txt`. |
| `build-installer.ps1` | Runs the release build, compiles the Inno Setup installer, signs the setup when configured, and writes both hashes. |
| `build-signing.ps1` | Optional Authenticode helper. It is a no-op without `SVU_SIGN_PFX` and fails the build if signing was requested but cannot complete. |
| `build-version.ps1` | Maps the semantic project version to Inno's four-part numeric file version. |
| `.github/workflows/release.yml` | Tag-driven public release build. Guards the tag against `<Version>`, README, notes, and `main`; builds on Windows; verifies hashes and package shape; creates a draft release for owner review. |
| `installer/SvuSessionsLauncher.iss` | Per-user installer definition: custom pre-install page, shortcuts, uninstaller, runtime checks, and install flow. |
| `installer/wizard-small.bmp` | The 55x55 app logo shown in the installer header. |
| `.gitignore` | Excludes build output, local state, logs, captures, and release artifacts. |
| `docs/` | Architecture, code map, legacy history, security, release workflow, window transitions, screenshots. |
| `src/SvuSessionsLauncher/` | The WPF launcher. |
| `src/SvuVoiceHelper/` | The 32-bit TrueSpeech decode/playback helper. |
| `tools/reliability/` | Lab instruments, not shipped: `parser-conformance` (receive-obligation fixtures), `socket-tap` (local session relay with arrival logging), `voice-priority` (host-priority policy checks), `waveout-header` (proves the WinMM header-move defect and the pinned/unmanaged fix shapes), and `chat-time` (proves the chat wall-clock normalization). Each has its own README. |

## `src/SvuSessionsLauncher` — host

| Path | Purpose |
| --- | --- |
| `SvuSessionsLauncher.csproj` | Target framework, version, icon, manifest, asset copy rules, package references. |
| `App.xaml` / `App.xaml.cs` | Application resources and the composition root: services, theme, login loop, session wiring, and the first startup log line naming the running build. |
| `AssemblyInfo.cs` | WPF theme/resource metadata. |
| `app.manifest` | DPI awareness, supported OS versions, and per-monitor behaviour. |
| `Themes/Theme.xaml` | Shared WPF brushes, styles, and control templates. |
| `Theming/ThemeManager.cs` | Parses theme/accent/header/ink settings, builds palettes, publishes the script-based composite app font once at startup, broadcasts changes, and holds the 28 whole-look presets (twelve visible in four columns, `forest-dark` appended last). |
| `Theming/ScriptFont.cs` | Loads `SVU Script.CompositeFont`, which resolves Arabic characters to Cairo and every other character to Rubik. |

### `Assets/` — the web UI

| Path | Purpose |
| --- | --- |
| `Assets/app.ico` | Application icon. |
| `Assets/login/index.html`, `login.css`, `login.js` | The sign-in page. Fixed 980×660 layout, no scrolling, error state that fits, local-only assets. |
| `Assets/studio/index.html`, `studio.css`, `studio.js` | The main studio: session list, filters, appearance panel, downloads table, launch door. The appearance drawer shows twelve presets in four fixed columns; the downloads drawer caches row nodes and skips an unchanged payload. |
| `Assets/chat/index.html`, `app.css`, `app.js` | The in-session chat, roster, screen-share state, reconnecting state, and composer; language-driven direction, matched composer metrics, and script-based font resolution for English and Arabic usernames. |
| `Assets/shared/window-resize.js` | Shared left/right/bottom edge and corner hit-testing that posts `resize` actions to the host. |
| `Assets/Fonts/` | Cairo and Rubik families with their OFL licence files, plus `SVU Script.CompositeFont`, which maps the Arabic ranges to Cairo and every other character to Rubik for the native chrome. Cairo is restricted to the Arabic Unicode ranges; Rubik is the Latin face. |

The pages are plain HTML/CSS/JS with no build step and no external CDN. That keeps the release
lean and means the UI works offline. Each page loads its CSS and JS with a `?v=` query string;
that string is the cache key, so bump it whenever the referenced file changes or an updated
install can keep serving the previous copy from the WebView2 cache.

### `Helpers/` — native window behaviour

| Path | Purpose |
| --- | --- |
| `WindowAnimator.cs` | The only entry point for minimize, maximize, restore, open, and close transitions. Applies state once, then dissolves the frozen frame. |
| `WindowSnapshot.cs` | Captures the window's pixels for the frozen frame. |
| `LayeredOverlay.cs` | A click-through layered window that presents snapshot frames at a constant opacity. |
| `WindowResizer.cs` | Edge and corner resize hit-testing and drag loop for borderless windows; never starts the loop unless the primary button is down, and a release watchdog cancels a lost button-up. |
| `WindowSizing.cs` | Clamps a window's design size to the primary work area, never below its minimum, before the reveal target is computed. |
| `WindowActivation.cs` | Restores foreground/taskbar behaviour after minimize and restore. |

### `Linktivity/` — the vendor protocol

| Path | Purpose |
| --- | --- |
| `LinkConnection.cs` | TCP transport, route negotiation, receive thread, `MessageReceived` / `Failed` events, and route/timeout diagnostics that separate a handshake failure from the steady-state infinite read. |
| `VendorHandshake.cs` | The vendor's fixed "SSL" preamble. Not TLS. |
| `Message.cs` | One 16-byte-header wire frame, flags, compression, and obfuscation helpers. |
| `Messages.cs` | Builders and parsers for join, heartbeat, roster, chat, voice, and viewport frames. Field order is protocol-critical. |
| `SessionEngine.cs` | The student session: join, roster, public chat, voice frames, viewport dispatch, and lifecycle, including the 30-second vendor HEART_BEAT that holds an application-idle link. Peer voice status is field-49 capability plus the vendor 2222 ms talk window; 2001/2002/3009 index-2 frames track the voice-control lifecycle without painting a remote mic (ADR-036). The voice event carries the sender, and `ResolveVoiceRole` maps it to the roster `Host`/`User` role without allocating a peer list. |
| `VoicePriorityPolicy.cs` | Pure host-priority decision for concurrent voice senders: host always accepted, non-host suppressed while the host has spoken within 2222 ms, one non-host turn while the host is silent, flush on host resume, and accept-all while the roster names no host. |
| `ChatTimestamp.cs` | Pure normalizer for the vendor's Java `Date.toString()` chat stamp. It accepts one- or two-digit days and recognizes unambiguous fixed offsets (UTC/GMT, EST/EDT, MST/MDT, PST/PDT, EET/EEST, CET/CEST, numeric `GMT±h[:mm]`). An offset is applied only when the converted viewer-local time is no later than receipt/archive load plus five minutes; otherwise the sender's wall clock is kept as floating ISO-8601. Ambiguous tokens (`AST`, `IST`, `CST`) keep the wall clock, and an unrecognized value returns an empty string. The token is sometimes right (`21:01:31 EET` is genuinely one hour behind local) and sometimes wrong (`12:30:40 EST` received at 12:35:58 local would move eight hours into the future). |
| `ChatTextDiagnostics.cs` | Counts-only classifier for inbound chat text used by the S-01 diagnostic. It separates literal U+003F on the wire from U+FFFD inserted by the UTF-8 decoder and never stores the message. |
| `ViewportProtocol.cs` | Decodes the screen-share command stream into a persistent BGRA buffer, with validated geometry and 64-bit tile arithmetic. |
| `BufferConversion.cs` | Little-endian integers and length-prefixed strings for the wire format. |

### `Localization/` and `Models/`

| Path | Purpose |
| --- | --- |
| `Localization/Loc.cs` | English and Arabic string tables, formatting, language detection, `Subset`, `LanguageChanged`, the terminal-neutral Unicode predicate `IsTerminalNeutral`, the Arabic RLM normalizer, the `FileCount` plural rules, and the `viewer.*` and `browser.failed` keys. |
| `Localization/ChatLanguagePayload.cs` | Serializes the one `language` message (code, direction, and the `chat.*` table) that the chat window posts. |
| `Models/SvuModels.cs` | Immutable records for programmes, courses, sessions, auth results, launch requests, and downloads. |

### `Services/` — data, state, and platform edges

| Path | Purpose |
| --- | --- |
| `AppPaths.cs` | The single source of truth for settings, log, diagnostic dumps, catalog, credential, and verified-update paths; migrates the legacy catalog once. |
| `AppSettings.cs` | Non-secret persisted preferences. Never stores a password. |
| `CredentialStore.cs` | `ICredentialStore` and the DPAPI current-user implementation. |
| `Log.cs` | Sanitized, rotating file logger. Strips URL queries and fragments, masks password-shaped values, masks registered account/password values, and removes legacy engine artifacts at startup. |
| `BuildIdentity.cs` | One startup line naming the informational version and source revision, file version, process id, architecture, installed/portable flavour, runtime, OS, and executable path; the path substitutes `%USERPROFILE%`/`%USERNAME%`. |
| `DisplayOptions.cs` | Process-wide display preferences (currently 12/24-hour clock) with a change event. |
| `IWebDemoService.cs` | The WebDemo contract and `WebDemoServiceException`. |
| `SoapWebDemoService.cs` | Live RPC/encoded SOAP 1.1 client; diagnostics-only raw reply dumps. |
| `CachedWebDemoService.cs` | Local catalog cache with background refresh and one-programme prefetch. |
| `UpdateChecker.cs` | One unauthenticated GitHub release-feed request, semver parsing and selection, the release-URL allowlist, setup and `SHA256SUMS.txt` asset discovery, asset URL/name policy, and checksum parsing. |
| `UpdateDownloader.cs` | Verified background download of the setup into local app data: streamed `.part`, 100 MiB cap, feed-size and published-SHA256 checks, rename only on success, and cached reuse. |
| `UpdateInstaller.cs` | Detects the per-user installed copy from the uninstall key, re-checks the setup digest and updates-root path, and starts the silent install with `/RELAUNCH=1`. |
| `ISessionConnection.cs` | The narrow session surface the chat/viewer depend on, plus `ViewportFrame`. |
| `ISessionLauncher.cs` | Session-opening contract and `SessionLaunchException`. |
| `LinktivitySessionLauncher.cs` | Host derivation, port 443, retry wrapper construction. |
| `LinktivitySessionConnection.cs` | Adapts engine events to the chat page's JSON; owns voice playback and the host-priority evaluation. Counts voice frames and bytes per connection, logs the sender role once, suppression/flush counts, the first frame with the helper PID, and a dispose summary with accepted/suppressed/flushes and first/last frame time. |
| `RetryingSessionConnection.cs` | Silent join retries, per-attempt timeout, synthetic `retrying` / `joinFailed` events, and attempt-boundary logs with elapsed time, exit code, offline/live state, and retry budget. |
| `VoicePlayback.cs` | Launches and feeds the x86 helper; 24-frame backlog cap and `Flush()` for host resume; mute and volume commands on a separate pipe. Logs helper exit, queue overflow, blocked writes, and flush counts without logging frame payloads. |
| `SvuDownloadClient.cs` | WebForms scraping for the recordings page: cookies, hidden fields, cascade posts, row parsing, multi-file link extraction, Range-resume downloads, and an internal base-URL constructor for tests. |
| `AvailabilityCache.cs` | Persistent per-session availability answers in `availability.json`: U+001F key over the filter fields plus class order and date, 12 h positive / 15 min negative TTL, 4,000-entry cap, atomic write, and a cold cache for a corrupt or wrong-schema file. |
| `RangeObservableCollection.cs` | `ObservableCollection` with an efficient range add. |
| `WebViewRuntime.cs` | One shared WebView2 environment, prewarmed at startup. |

### `ViewModels/`

| Path | Purpose |
| --- | --- |
| `MainViewModel.cs` | Studio state: filters, modes, session list, selection, launch, appearance, diagnostics, status text. |
| `LoginViewModel.cs` | Sign-in fields, busy state, key-backed `ErrorMessage`/`HasError`, auto sign-in, credential persistence. |
| `DownloadsViewModel.cs` | Downloads window: lazily constructed WebForms client on the thread pool, single-class sequential and three-worker all-classes availability, a prepared client reused for ten minutes on the same chain, eager/lazy helpers, row stealing by cache key, the `AvailabilityCache` lookup and complete-pass save, the fixed header layout, filter persistence and validated restore, row selection, queue, progress, cancellation, file naming, and key-backed row notes, status, errors, and finished summary with a language-change walk. |
| `ObservableObject.cs` | Minimal `INotifyPropertyChanged` base. |
| `RelayCommand.cs` | Synchronous and asynchronous `ICommand` with can-execute refresh. |

### `Views/`

| Path | Purpose |
| --- | --- |
| `LoginWindow.xaml` / `.xaml.cs` | Fixed sign-in window; hosts the login page; posts state and receives input. |
| `MainStudioWindow.xaml` / `.xaml.cs` | Studio window; WebView bridge, resize grips, downloads state, background downloads-projection warm-up, theme/language pushes, the update banner projection with background download/progress/retry/install state, navigation guard. |
| `ChatWindow.xaml` / `.xaml.cs` | Session window; prewarm/reveal, chat/voice/leave actions, connection event relay, language push, a caption forced LTR with flow-relative margins, external-link guard. |
| `ViewerWindow.xaml` / `.xaml.cs` | Screen-share viewer; BGRA frame copy, Reset/1.25x/1.5x/2x exact broadcast presets, Max as the largest uniform fit, disabled scrollbars with no panning, a manual resize that letterboxes and clears the preset, measured chrome, localized chrome that follows `LanguageChanged` without reopening, independent lifetime. |

## `src/SvuVoiceHelper` — 32-bit audio helper

| Path | Purpose |
| --- | --- |
| `Program.cs` | Reads length-prefixed records from stdin, decodes frames, and dispatches playback/control commands. Live playback queues one 240 ms decoded frame per device buffer; file/WAV output stays block at a time. `--stress <sec>` / `--double` exercise the real device path without a session, `--frame` feeds the live 240 ms unit, and `--gc` adds a forced compacting collection about once per second. |
| `TrueSpeechDecoder.cs` | Wraps the OS TrueSpeech ACM codec; logs prepare/convert/empty failures and reopens the stream after a failure. |
| `WavePlayer.cs` | `waveOut` playback with four pinned `WAVEHDR` slots in one blittable array (the driver keeps each pointer until completion); counts starved/prepare/write/unprepare blocks, resets a failed header, and writes a close summary. |
| `SessionVolume.cs` | Core Audio per-process mute and volume for the helper's own session. |
| `Native.cs` | P/Invoke declarations for ACM, `waveOut` (header pointers as `IntPtr`), and Core Audio. |
| `SvuVoiceHelper.csproj` | x86 target, framework-dependent, invariant globalization. |

## Conventions

- **Namespaces follow folders.** `SvuSessionsLauncher.Services`, `.ViewModels`, `.Views`,
  `.Linktivity`, `.Helpers`, `.Theming`, `.Localization`, `.Models`.
- **Vendor-facing files keep vendor names and field order.** `Messages.cs`, `Message.cs`, and
  `ViewportProtocol.cs` are close to the captured protocol on purpose; do not "clean up" the
  ordering.
- **One concern per service.** Network, persistence, logging, and window behaviour each have a
  single owner.
- **Comments explain why, not what.** Protocol quirks, timing constraints, and failure
  trade-offs are documented at the point where they matter.
- **No dead code.** Removed features are deleted rather than left behind behind flags.
