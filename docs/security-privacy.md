# Security and privacy

This document describes what the launcher stores, where it goes, how it is protected, and which
risks are accepted because they belong to the university's services rather than this client. It
is written for reviewers and for anyone deciding whether to trust a release.

## Scope

The launcher is an unofficial student client. It talks to four external systems:

| System | Endpoint | Transport | Authentication |
| --- | --- | --- | --- |
| WebDemo SOAP service | `https://svuis.svuonline.org/SVUIS/WebDemo_wservice/NewSessions2.php?wsdl` | HTTPS | Student username/password as SOAP arguments |
| Recordings page | `http://sessions.svuonline.org/new/` | Plain HTTP | None; public page |
| Linktivity meeting servers | `classN.svuonline.org:443` | Vendor TCP protocol, **not TLS** | Session link id and display name |
| GitHub releases API | `https://api.github.com/repos/qusielh/svu-sessions-launcher/releases` | HTTPS | None; public, unauthenticated |

There is no telemetry, analytics, crash-reporting service, or third-party SDK. The only outbound
traffic is what a user action requires, plus one background release-feed request per launch. That
request carries the client IP, a `SvuSessionsLauncher/<version>` user agent, and the running
version; it carries no student account, password, session, or usage data. A failure or rate limit
is silent.

When the feed names a newer release, an installed copy downloads that release's setup from the
GitHub asset URL over HTTPS into `%LOCALAPPDATA%\SVU Sessions Launcher\updates\`. The download
carries no account data. Nothing runs until the user clicks "Restart and update", and the file
must match the release's published SHA256 before it is started. A portable copy never downloads
and keeps a link to the release page. Current builds are not code-signed, so the update path
trusts GitHub TLS plus the published digest, not a signing identity. The release workflow can sign
future builds when a certificate is configured, but the updater does not read Authenticode; the
SHA256 check remains the gate either way.

## Data inventory

| Data | Where it lives | Protection |
| --- | --- | --- |
| Username | `%APPDATA%\SVU Sessions Launcher\settings.json` | Plain text; it is not a secret |
| Password (optional) | `%LOCALAPPDATA%\SVU Sessions Launcher\credentials.dat` | DPAPI, current-user scope, app entropy |
| Language, theme, filters, endpoints | `settings.json` | Plain text |
| Programme/course catalog | `%LOCALAPPDATA%\SVU Sessions Launcher\catalog.json` | Plain text cache |
| Availability answers | `%LOCALAPPDATA%\SVU Sessions Launcher\availability.json` | Plain text cache: term/programme/course/class/order/tutor/date and recording URLs; no credentials or account name |
| Log | `%APPDATA%\SVU Sessions Launcher\error.log` (+ `.previous.log`) | Sanitized before write |
| Raw SOAP replies | `%APPDATA%\SVU Sessions Launcher\responses\` | Only during explicit Diagnostics; cleared at start and capped |
| Downloaded recordings | User-chosen folder, default `Downloads\SVU Sessions` | Plain files; `.part` while downloading |
| Downloaded update setup | `%LOCALAPPDATA%\SVU Sessions Launcher\updates\<tag>\` | Plain file; accepted only when its size and SHA256 match the release's `SHA256SUMS.txt` |
| WebView2 profile | Runtime-managed under the app's user data folder | Runtime defaults |

Settings, credentials, the catalog cache, and the availability cache are written to a sibling
`.tmp` file and moved over the destination, so a crash or a failed write leaves the previous copy
intact. The availability cache is capped at 4,000 entries and is saved only after a complete
availability pass; a cached link that the archive has since purged fails through the normal 404
path. It contains no password, token, or account name.

The repository contains no credentials, tokens, API keys, or passwords. Public screenshots and
commit metadata can still identify people: the screenshots blur tutor and participant names, and
the signed-in student's account name is shown with its suffix masked, not removed. Treat a
screenshot or log as private until you have checked it.

## Credentials

### Sign-in

The password is typed into the local sign-in page and posted to `LoginViewModel` as a WebView2
message. It is held in memory for the authenticated session and sent only to the HTTPS SOAP
endpoint as method arguments. The service does not use WS-Security; this is the university's
contract, not a choice made here.

### Remember password

When the user enables "remember password" or auto sign-in, `DpapiCredentialStore` encrypts the
password with `ProtectedData.Protect(..., DataProtectionScope.CurrentUser)` and app-specific
entropy. The result is a base64 map keyed by username under `%LOCALAPPDATA%`. Another Windows
account on the same machine cannot decrypt it. Malware running as the same user can, which is
the normal DPAPI boundary and is documented rather than overstated.

A failed encryption is logged without the secret and treated as "not remembered". It never blocks
a sign-in that the service already accepted, because remembering the password is local
convenience, not authentication state. A hand-edited map that repeats an account in two casings is
folded last-wins instead of being read as an empty store.

Disabling "remember" removes the stored entry. Auto sign-in requires the saved password, so
turning off "remember" also turns off auto sign-in. Auto sign-in runs only on the first prompt at
startup; after an explicit sign-out the user must type the password again, so "sign out" cannot
loop straight back in.

### Password in the local page payload

`LoginWindow.SendState()` includes the current password in the JSON state sent to the local
WebView2 page so the field can be prefilled. This is a local, packaged `file:` page, not a
network response. DevTools, default context menus, and status-bar hints are disabled in
Release, and the window cancels navigation away from `file:`. A debugger attached to the process
could still read the value; that is outside the threat model. The alternative — never echoing
the password back — would break prefill and "show password" without removing the in-memory copy
that sign-in already needs.

## Local paths

`AppPaths` is the only place that composes paths:

- `%APPDATA%\SVU Sessions Launcher`
  - `settings.json`
  - `error.log`, `error.previous.log`
  - `session-debug.log` (retired Java engine only; deleted at startup)
  - `responses\` (diagnostics only)
- `%LOCALAPPDATA%\SVU Sessions Launcher`
  - `credentials.dat`
  - `catalog.json`

Earlier builds used `%LOCALAPPDATA%\SvuSessionsLauncher` for the catalog. `AppPaths` copies that
file once if the new location is empty; the old file is left alone because it is only a cache.

## Logging

`Log.Write` sanitizes every line before it reaches disk:

- URL query strings and fragments are stripped; the endpoint survives without them (`?wsdl` and
  `#access_token=...` are both removed). URL userinfo (`user:pass@host`) is removed too.
- `password`, `pwd`, `secret`, `token`, and `api-key` assignments are masked in `key=value`,
  `key: value`, and JSON/XML shapes.
- XML `<passWord>...</passWord>` elements are masked.
- Values registered with `Log.RegisterSensitive` are masked by exact, case-insensitive match:
  the account and password are registered when the sign-in view model is created and again
  immediately before `checkUserPass`, and the service registers them once more at the wire
  boundary. This covers the WebDemo `Not Found <user>` row and any other echo, in plain, angle,
  quoted, parenthesized, Unicode, email, or numeric form, without guessing which words in ordinary
  prose are identifiers. Unregistered prose is left intact, including
  `SvuVoiceHelper.exe not found next to the launcher` and `The file was not found v2 in the
  folder.` A value the app never registers is not recognized; the app only submits the account
  and password it holds. Very short registered values over-redact by design.
- The retired Java engine's `session-debug.log` and its `engine: 4:` account lines are deleted at
  startup. The current client never writes or reads that frame dump. A copy left in a
  different working directory is outside the app's roaming folder and is not removed.
- Lines are capped at 8,000 characters.
- The file rotates at 1 MB to `error.previous.log`, so it cannot grow without bound.
- The startup build line goes through `BuildIdentity.SanitizePath`, which replaces the Windows
  profile and user name with `%USERPROFILE%` and `%USERNAME%`. It carries the version/commit,
  file version, PID, architecture, install flavour, runtime, and OS, never a token or account.
- Chat diagnostics are counts only. Voice diagnostics record route/control numbers, frame and
  byte counts, first/last frame time, helper PID/exit code, queue depth, and blocked-write
  duration; the voice payload and endpoint value are never logged.

The log is still local diagnostic data. It can contain hostnames, session ids, class ids, and
error text. Treat it as private when sharing a bug report; the sanitizer removes credentials,
not every operational detail.

## Diagnostics

`SoapWebDemoService.DiagnosticsAsync` sweeps the read methods across option values. Raw replies
can contain account data, so:

- `_diagnostics` is true only for the duration of an explicit Diagnostics run.
- `DumpResponse` is a no-op during normal browsing.
- The dump folder is cleared at the start of each run.
- Output is capped (64 files, 1,000,000 characters).

Diagnostics is a developer/support tool, not a background feature. A user who runs it should
still treat the folder as sensitive and delete it afterwards.

## WebView2 hardening

All three surfaces (sign-in, studio, chat) set:

- `AreDevToolsEnabled = false`
- `AreDefaultContextMenusEnabled = false`
- `IsStatusBarEnabled = false`

Each surface also allows only its own packaged page. A `NavigationStarting` handler compares the
parsed `file:` URI's local path with that window's page path, ignores the query, and cancels every
other navigation. This includes the sign-in window, which previously had no handler. The chat
page hands validated `http`/`https` links to the default browser and marks every new-window request
handled; the sign-in and studio windows cancel new windows. The rule lives in
`Services/LocalPageNavigation.cs` so a new surface cannot ship with a weaker check.

The shared WebView2 environment passes Chromium switches that stop background/occluded windows
from being throttled. It does not open a remote-debugging port.

## Network and transport limits

These are properties of the university's services and the vendor protocol, not client features
that were skipped. Where the client can protect the user without breaking interoperability, it
does; where it cannot, the constraint is stated here.

### WebDemo SOAP: HTTPS

The live endpoint is HTTPS and the client validates the certificate through the platform HTTP
stack. Credentials travel as SOAP arguments, as the service requires. There is no custom
certificate bypass.

### Recordings page: plain HTTP

The university's recordings page is served over plain HTTP. The client uses it because that is
the only published interface. The page is unauthenticated and the client sends no credentials to
it. The risk is network observation or tampering with the downloaded recordings on a hostile
network. On 2026-11-26 the same host refused HTTPS even with TLS 1.2 forced, so there is no secure
endpoint to switch to today. If the university publishes one, change `SvuDownloadClient.BaseUrl`
and re-run the live download harness. Recommendations:

- Prefer a trusted network for large downloads.
- Verify the file plays and matches the expected session.
- Do not treat downloaded files as trusted executables; they are media files with a `.lrec`
  extension.

The downloader sanitizes file and folder names, strips path separators, avoids reserved Windows
device names in every form (`NUL.lrec`, `CON.txt`, `COM¹`), and resolves collisions with a
numeric suffix. Downloads resume with HTTP Range requests and a `.part` file; a failed download
never overwrites a completed one.

### Linktivity: vendor protocol, not TLS

This is the most important limitation. The vendor calls its handshake "SSL", but that name is
misleading:

- The handshake is a fixed client/server preamble, not a TLS negotiation.
- No certificate is validated.
- The client implements no cipher, so session traffic is unencrypted.

Anyone on the network path could observe or alter session traffic. Fixing this requires the
university's session service to support real transport security; the client cannot add TLS
without breaking interoperability. The limitation is stated here, in the README, and in the
release notes so users can make an informed choice.

### DNS and hosts

Meeting hosts are derived from the student URL when it looks like `classN.svuonline.org`;
otherwise from the session's server number. The client does not accept an arbitrary host from
the page. The SOAP endpoint is configurable in `settings.json` for development; a release user
should leave it at the default.

## Microphone and audio privacy

The 2017 client had student mute and tutor force-mute, but starting a broadcast switched every
student microphone on by default. Tutors had to re-mute students constantly, and the student
audio path itself stuttered and produced noise that turned the tutor's voice into gibberish for
every student in the room. Mid-session joins and rejoins triggered it; it was not room echo.

This beta does not open a capture device. The full mute is temporary: student audio stays off
until audio transfer and sharing are split and the university's backend behavior is understood.

- The launcher never opens a capture device.
- The student client never transmits microphone audio.
- `SvuVoiceHelper.exe` is decode/playback only.
- Mute and volume apply to the helper's own Core Audio session, not the system mixer.
- The status bar reports the microphone as muted so the behaviour is visible, not silent.

## Release integrity

- Releases are framework-dependent zips; they do not bundle the .NET runtime or Java.
- `build-release.ps1` removes WebView2 platform folders the x64 build does not use and strips
  XML documentation files, keeping the asset lean.
- The build prints a SHA256 for the zip and setup. Publish both hashes with the release and compare
  them after download. The digest proves the file matches the published asset; it does not prove
  the program is harmless.
- Current builds are not code-signed, so Windows SmartScreen may warn on first run. That is a
  distribution limitation, not a reason to disable system protections. The release workflow signs
  the launcher, helper, and setup when a code-signing certificate is configured; signing proves
  publisher identity and byte integrity after signing, not safety.

## Threat model

**Defended against**

- Another local Windows account reading the saved password (DPAPI).
- Casual credential leakage through a shared log (sanitization).
- A compromised or malicious web response navigating the host or opening DevTools (navigation
  guards, DevTools off, external links validated).
- Path traversal or reserved-name collisions in downloaded file names.
- Silent system modification (no bundled runtime, no silent codec install).
- Background data collection (no telemetry; the one release-feed request is read-only and
  carries no account or usage data).

**Not defended against**

- Malware running as the same user (it can use DPAPI and read process memory).
- A network attacker on the Linktivity path (no TLS) or the recordings path (plain HTTP).
- A compromised university server or a malicious meeting host.
- Physical access to an unlocked machine.
- Screen capture by other software.
- A user who runs Diagnostics and shares the raw dump folder.

## Verification checklist

Before publishing a release:

1. `dotnet build SvuSessionsLauncher.slnx -c Release` is clean (0 warnings, 0 errors).
2. `rg -n "password|secret|token|api[_-]?key"` over the source shows only masked logging,
   credential handling, and protocol field names — no hard-coded secrets.
3. `git status` contains no `settings.json`, `credentials.dat`, `error.log`, `responses/`, or
   `catalog.json`.
4. DevTools is false in `LoginWindow`, `MainStudioWindow`, and `ChatWindow`.
5. Raw response dumps are gated on `_diagnostics` and the folder is cleared at the start.
6. The release zip contains no `.pdb`, no XML docs, no arm64/x86 WebView2 runtimes, and no local
   WebView2 profile.
7. The published SHA256 matches the built zip.
8. README screenshots render from the repository and show blurred tutor names.
9. The pre-release harness checks pass (navigation policy, download names, log sanitizer,
   atomic replace, legacy cleanup), and the live log has no secret-shaped assignments, query
   strings, fragments, userinfo, or saved-account occurrences.

## Reporting a security issue

Do not open a public issue with credentials, raw logs, or personal data. Contact the maintainer
through the repository's private reporting channel, or open a minimal issue that says a private
report is available. Include the launcher version, the affected surface, and reproduction steps
without real account data.
