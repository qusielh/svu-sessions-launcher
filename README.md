# SVU Sessions Launcher

**3.0.0-beta.2** — a free, unofficial, student-only Windows client for Syrian Virtual University
online sessions.

It replaces the 2017 VB6 launcher with a .NET 10 and WebView2 app. Sign in, browse programmes and
sessions, join a live session, use chat and the shared screen, and download recordings, in English
or Arabic. The university's WebDemo services and the Linktivity session protocol are unchanged.

This is beta software. The student flows work, but features may change and bugs are expected.
Reports with a log file are welcome in
[Issues](https://github.com/qusielh/svu-sessions-launcher/issues).

## Download

Download only from this repository's
[releases page](https://github.com/qusielh/svu-sessions-launcher/releases/latest). The latest
release has two downloads and a checksum file:

- `SVU-Sessions-Launcher-3.0.0-beta.2-win-x64-setup.exe` — recommended. Per-user install, Start
  Menu shortcuts, and an uninstaller. It checks the .NET 10 Desktop Runtime (x64) and WebView2
  before copying files.
- `SVU-Sessions-Launcher-3.0.0-beta.2-win-x64.zip` — portable. Extract it and run
  `SvuSessionsLauncher.exe`. The zip does not check the runtimes; install them first.

The release also publishes `SHA256SUMS.txt`; compare it after download. The in-app updater
requires the setup's line in that file. Older betas stay published beside the current one, so
`3.0.0-beta.1` remains available if a newer build misbehaves.

Starting with the next release, the setup and zip are built by GitHub Actions from the exact
commit the release tag points at. The workflow creates a draft, and the maintainer reviews the
assets and notes before publishing it. A tag that does not match the project version or does not
point at `main` is rejected. The checksum proves that a download matches the published asset; it
does not prove that the program is harmless. This project is unofficial and not endorsed by SVU.

Windows 10 or 11 x64, the .NET 10 Desktop Runtime (x64), and the WebView2 Runtime are required.
Tutor voice also needs the .NET 10 Runtime (x86) and the TrueSpeech codec. The installer checks
the first two and warns about the rest. Current builds are unsigned, so SmartScreen may warn on
first run. If a code-signing certificate becomes available, later builds can be signed and Windows
will show the publisher; the in-app updater still checks the published SHA256.

The launcher checks the public release feed once per launch and shows a dismissible banner when a
newer version exists. It sends no account data. On the installed build, the setup downloads in
the background and is checked against the release's published SHA256; the banner then offers one
"Restart and update" click. The portable build keeps a "View release" link. Nothing installs
without that click.

## Why it exists

The rebuild started from a compiled 2017 client, not source. A stopwatch run on the same machine
and session put the old cold join at **20.9 seconds**; the new client joins in about **0.2 seconds**
on a fast path and **6–8 seconds** on a slower one. Most of the old delay was the bundled Java 6
runtime and WebDemo applet.

The old client also forced workarounds that students treated as normal:

- **Fixed windows and no viewer zoom** — students lowered the desktop resolution or used Magnifier
  to read a small share.
- **A microphone bug** — starting a broadcast switched every student mic on, and the unstable
  student audio path could turn the tutor's voice into gibberish for the whole room.
- **A 100% volume ceiling** — a quiet tutor meant headphones or a third-party booster.
- **Recordings outside the app** — a browser, a second sign-in, and a five-step search.
- **Arabic bolted on** — clipped labels and reversed lines.
- **A drop meant starting over** — no retry, and raw or missing errors.

The full problem → student workaround → cause → fix table is in
[docs/what-we-fixed.md](docs/what-we-fixed.md). The measured detail is in
[docs/legacy-launcher.md](docs/legacy-launcher.md).

## Screenshots

![The old 2017 launcher and the 3.0.0 beta side by side](docs/images/compare.png)

| English | العربية |
| --- | --- |
| ![SVU Sessions Launcher, English](docs/images/new-launcher-en.png) | ![مشغل الجلسات المتزامنة، العربية](docs/images/new-launcher-ar.png) |

Tutor names are blurred. The old screenshots are the 2017 VB6 client; the new ones show this
build.

![The 2017 room chat and the 3.0.0 beta room chat side by side](docs/images/chat-compare.png)

The old chat was locked to its own small window. The new one resizes with the app and keeps the
same session history and protocol. Student usernames and avatar initials are blurred in both.

### Live session

![A live class on 2026-12-04: the shared broadcast, session chat, and member list](docs/images/live-session-overview.png)

The 2026-12-04 class: the tutor's shared PDF on the left, the session chat and member list on the
right. Other participants' names and avatars are blurred; the signed-in student's own messages stay
visible with the account suffix masked.

![Live session chat and member list](docs/images/live-session-chat.png)

Live chat and the member list. Other participants and their avatars are blurred. The Arabic
layout, message times, and sender styling are as rendered by the client.

![The session viewer showing the tutor's shared desktop](docs/images/live-session-viewer.png)

The session viewer at the broadcast's native 1:1 size, with the 1.25x/1.5x/2x/Max presets and the
session volume control.

## What it does

- Sign in (with optional saved password and auto sign-in), browse programmes, courses, and
  sessions, then join in-process.
- Session roster, chat with clickable links that open in your default browser, a shared-screen
  viewer with Reset/1.25x/1.5x/2x/Max zoom, and tutor audio with mute and 0–300% volume.
- Recordings in the app: term → programme → course → tutor → class, then queue, progress, cancel,
  retry, and Range-resume downloads. The last filter choices are remembered.
- English and Arabic with live switching, light and dark themes, accent presets, and a custom
  accent colour.
- A bounded reconnect loop that keeps the chat open and shows a Retry action instead of closing.
- A verified update path: the installed build downloads the next setup in the background, checks
  its published SHA256, and restarts into it on one click; the portable build links to the
  release page.

## Technical

The app is one x64 WPF process. The sign-in, studio, and chat surfaces are local HTML/CSS/JS pages
hosted in WebView2; there is no CDN and no JavaScript build step. C# owns state, validation, and
network work, and the pages talk to it over a narrow batched bridge. Linktivity runs in-process.
A separate 32-bit `SvuVoiceHelper.exe` decodes the university's TrueSpeech stream.

```text
src\SvuSessionsLauncher\   WPF host, services, view-models, views
  Assets\                  login, studio, and chat pages; fonts
  Linktivity\              vendor protocol and session engine
  Services\                SOAP, catalog, credentials, downloads, voice
src\SvuVoiceHelper\        32-bit TrueSpeech decode/playback helper
installer\                 Inno Setup script
```

Build with the .NET 10 SDK:

```powershell
dotnet build .\SvuSessionsLauncher.slnx -c Release
```

Package the portable zip, or the zip and the setup installer (needs Inno Setup 6):

```powershell
.\build-release.ps1
.\build-installer.ps1
```

Artifacts go to `dist\`. See [docs/code-map.md](docs/code-map.md) for a per-file map and a
reviewer's reading order.

## Beta limits

Deliberate scope decisions, not missing pieces of the student flow:

- **Tutor and host mode.** This is a student client; tutor and host accounts are rejected. The
  2017 client could host or tutor, but those controls and the participant flow need their own
  rebuild.
- **Student voice.** The microphone stays off while audio transfer and sharing are split.
- **Notifications and private messaging.** Session chat is included; one-to-one messages and
  background alerts are not.
- **A modern codec.** Tutor voice still uses the university's TrueSpeech stream.
- **Recording playback.** Recordings download as `.lrec` files; the app does not play or convert
  them to another format.
- **Opening the student account page inside the app.**

Inherited from the university's services, not fixable in the client alone:

- **Linktivity is not TLS.** The vendor handshake is a fixed preamble; the client implements no
  cipher. Session traffic is effectively unencrypted.
- **The recordings page is plain HTTP.** The client sends no credentials there, but a hostile
  network could observe or alter a download.
- **TrueSpeech is old and 32-bit.** The service sends it, so the client must decode it.

## Known issues

`3.0.0-beta.2` has three confirmed defects. Their fixes are on the development line but are not
in this download.

- **Tutor audio can lose the end of a burst.** A short part of the tutor's speech can be cut off
  when the server sends a burst; rejoining the session has restored audio.
- **A microphone icon can stay lit.** The launcher never opens a microphone; the icon is a display
  bug in this beta.
- **Archived chat times can be off.** A recorded message can show the sender's clock when its time
  zone is wrong; the recorded sample was about two hours off. Live chat is not affected.

There is also one report of question marks replacing chat text; the cause is not confirmed.
Workarounds, status, and the checks that passed after release are in
[docs/known-issues.md](docs/known-issues.md). Beta.3 is not scheduled; it waits for a live class
to confirm the audio fix.

## Security

- The optional saved password is encrypted with Windows DPAPI in current-user scope and
  app-specific entropy, and stored under `%LOCALAPPDATA%`. Only the username stays in settings.
- Logs are sanitized before they reach disk: URL queries, fragments, userinfo, password-shaped
  values, and the registered account are masked. Logs rotate at 1 MB.
- WebView2 DevTools and default context menus are disabled. There is no telemetry or third-party
  SDK. The only background request is the release-feed check.
- Do not post credentials, raw logs, or personal data in a public issue. Report a security
  problem through the repository's private vulnerability reporting channel.
- A log is sanitized for credentials but still contains hostnames, session ids, and error text.
  Read it before sharing and remove anything you do not want public.

The full data flow and threat model are in [docs/security-privacy.md](docs/security-privacy.md).

## How it was built

The rebuild used AI coding assistants for research, implementation, and documentation. The app
itself contains no AI model, calls no AI service, and sends no telemetry. Changes are built and
tested against the checks in this repository; live class checks are done by the maintainer on a
real student account.

## Documentation

| Document | Contents |
| --- | --- |
| [what-we-fixed.md](docs/what-we-fixed.md) | The old problems, student workarounds, causes, and fixes |
| [legacy-launcher.md](docs/legacy-launcher.md) | The 2017 client in detail, with measurements |
| [architecture.md](docs/architecture.md) | Process model, startup, windows, services, session stack |
| [code-map.md](docs/code-map.md) | Every folder and file, plus a reading route |
| [security-privacy.md](docs/security-privacy.md) | Credentials, local data, logging, transport |
| [known-issues.md](docs/known-issues.md) | Confirmed defects in the current beta, workarounds, and status |
| [release-workflow.md](docs/release-workflow.md) | Versioning, packaging, and publishing |
| [window-transitions.md](docs/window-transitions.md) | The dissolve system |

## Contributing

Issues and pull requests are welcome. Include the launcher version and, for a session problem, the
relevant part of the log after checking it for personal data. Do not include passwords, session
ids, usernames, or screenshots with other students' names. Security reports go through the
private channel, not a public issue.

## Credits

Cairo and Rubik are included under the SIL Open Font License.
[Microsoft.Web.WebView2](https://learn.microsoft.com/microsoft-edge/webview2/) hosts the UI.

## License

MIT License. See [LICENSE](LICENSE). This project is unofficial and not endorsed by SVU.
