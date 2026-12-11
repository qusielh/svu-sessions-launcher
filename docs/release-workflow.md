# Release and update workflow

This is the repeatable process for changing the launcher and publishing it. It covers a normal
feature release and a small patch. Published betas are immutable: a fix ships in the next beta.
The goal is that code, documentation, screenshots, and the GitHub release never drift apart.

## Versioning

The project uses semantic versioning with a beta suffix:

- `3.0.0-beta.1` — the first public beta, released 2026-12-04. It stays published as the baseline
  for later betas.
- `3.0.0-beta.2` — the second public beta, released 2026-12-04. It is the current release and adds
  the 240 ms tutor-audio fix.
- `3.0.0-beta.3` — the next beta, not published yet.
- `3.0.0` — first stable release.
- `3.0.1` — patch after stable.

Public betas stack. Each verified beta stays published beside the ones before it, so students can
see the project's history and download an older build if a newer one misbehaves. Do not delete or
replace a published release except for a security or integrity emergency, and record that
decision first. `3.0.0-beta.1` is the first beta and stays the first entry in that history.

The version has two sources of truth:

1. `src/SvuSessionsLauncher/SvuSessionsLauncher.csproj` → `<Version>`.
2. `README.md` → the bold version line at the top.

`build-release.ps1` and `build-installer.ps1` read the project version and use it in the asset
names, so those two must match. Release notes and the Git tag use the same string with a `v`
prefix (`v3.0.0-beta.1`).

The release workflow enforces this. A tag whose version does not match `<Version>`, whose README
bold line is stale, whose release notes file is missing, or that does not point at a commit on
`main` fails before anything is built. Tag the exact commit that contains the bump and the notes.

The installer's executable properties need a four-part numeric version, so `build-version.ps1`
derives it from the project version and `build-installer.ps1` passes it to Inno:

| Project version | Installer file version |
| --- | --- |
| `3.0.0-beta.1` | `3.0.0.1` |
| `3.0.0-beta.2` | `3.0.0.2` |
| `3.0.0-beta.3` | `3.0.0.3` |
| `3.0.0` | `3.0.0.0` |
| `3.0.1` | `3.0.1.0` |
| `3.0.0.4` | `3.0.0.4` |

The prerelease number becomes the fourth part; an explicit fourth part wins. The helper rejects a
missing, non-numeric, or out-of-range part instead of shipping stale file properties. The `.iss`
still has a fallback literal for a manual ISCC run, but the release path always supplies the
derived value.

## Branch and commit style

`main` is the public line and the release line. Every approved fix lands as its own commit, in the
order it was verified, with the code, comments, README, and docs that belong to it.

- Do not accumulate fixes and land them later as one release commit. A release is a tag on the
  line, not a squash of it. If a regression appears later, the history must identify one change
  and its reason.
- One logical change per commit. Do not mix a UI fix, a protocol change, and a documentation
  rewrite in one commit.
- Stage explicit paths. `git add -A` can sweep a local log, a private note, or a generated file
  into the public repository; `git status --short` must show only the files this change owns.
- Commit messages are imperative and scoped: `fix(downloads): keep uncached rows mapped`,
  `docs(update): record the release contract`. The body states why, what changed, the
  alternatives considered, and the verification.
- Documentation changes in the same commit as the behavior they describe when the behavior and
  its description are one change; a later docs-only correction may be its own commit.
- Keep generated files, logs, local settings, and screenshots that are not part of the docs out
  of commits.
- A long feature may use a short-lived branch, but it is fast-forwarded or its commits are
  cherry-picked one at a time. Do not merge with a merge commit or squash the public line.
- Never push a private development branch, its audit documents, or an account identifier to the
  public repository. The public tree is code plus the user-facing docs that are already here.

## Pre-flight checklist

Run this before touching the version:

- [ ] The owner explicitly approved this public release. Without that approval, stop here and do
      not create, delete, or replace a release. Never publish on your own judgment.
- [ ] Older releases stay published. Do not delete or retag one to make room for this release.
- [ ] If the change touches sign-in, the session list, audio, chat, sharing, or the viewer, the
      affected flow was exercised in a real session, or the remaining live check is stated
      honestly in the release notes.
- [ ] `dotnet build SvuSessionsLauncher.slnx -c Release` is clean (0 warnings, 0 errors).
- [ ] `dotnet run --project .\tmp\update-harness\UpdateHarness.csproj -c Release --nologo` reports
      93 checks, 0 failures (or the current count after a deliberate harness change).
- [ ] The main flows were exercised: sign-in, session list, join, chat, screen share, leave,
      sign-out, downloads open/filter/download/cancel.
- [ ] English and Arabic both render correctly; the downloads table header and rows share the
      same start edge, with and without a scrollbar.
- [ ] Window transitions (minimize, maximize, restore, open, close) are smooth in studio, chat,
      viewer, and sign-in.
- [ ] No launcher window is left open after testing.
- [ ] Security checklist in [security-privacy.md](security-privacy.md) passes.
- [ ] Documentation reflects the change: [architecture.md](architecture.md),
      [code-map.md](code-map.md), [security-privacy.md](security-privacy.md), and README as
      needed.
- [ ] Screenshots still show the current UI. Recapture from the real app if the visible layout
      changed; blur tutor names, and blur student usernames and avatar initials in chat images.
- [ ] Any timing claim names the action measured and the conditions, and comes from a recorded
      run. Compare join to join, not app startup to join.
- [ ] The version bump is already on `main`; the tag will point at that commit.
- [ ] `docs/releases/<version>.md` exists and the README bold version line matches `<Version>`.
- [ ] If this release should be signed, the `SIGNING_PFX_BASE64`, `SIGNING_PFX_PASSWORD`, and
      optional `SIGNING_TIMESTAMP_URL` secrets are set and the certificate is valid. If they are
      not set, the release is unsigned and the notes must say so.
- [ ] [Inno Setup 6](https://jrsoftware.org/isdl.php) is installed if this release includes the
      installer. The workflow installs it on the runner.

## Automated release build (GitHub Actions)

The public release is built by `.github/workflows/release.yml` from the exact commit the tag
points at. This is the primary path; the manual commands later in this file are the fallback when
Actions is unavailable or a local rebuild is needed.

**Trigger.** Pushing an annotated tag `v<version>` runs the build. A manual run
(`workflow_dispatch`) builds the current default-branch commit and uploads the assets without
creating a release, so the pipeline can be exercised without a tag.

**Guards.** The run stops before building when:

- the tag version and `<Version>` in `src/SvuSessionsLauncher/SvuSessionsLauncher.csproj` differ;
- `README.md` does not show the same bold version;
- `docs/releases/<version>.md` is missing;
- the tagged commit is not reachable from `origin/main`.

The last guard keeps releases on the public line. Tagging a `dev` commit fails even if the code is
identical, because the public history must contain the source that produced the assets.

**Build.** `windows-latest`, .NET 10, and Inno Setup 6 from Chocolatey. The workflow runs
`build-installer.ps1`, so the assets are the same zip and setup the manual path produces. It then:

- checks both SHA256 values against `SHA256SUMS.txt`;
- checks the setup's four-part file version;
- opens the zip and checks the required files and exclusions (no PDB, XML docs, arm64/x86
  runtimes, or WebView2 profile);
- verifies Authenticode signatures on the setup, launcher, and helper when signing is configured.

**Signing.** Signing is optional and is skipped cleanly when no certificate is configured. To
enable it, add repository secrets:

| Secret | Meaning |
| --- | --- |
| `SIGNING_PFX_BASE64` | The `.pfx` file, base64-encoded. |
| `SIGNING_PFX_PASSWORD` | The `.pfx` password. |
| `SIGNING_TIMESTAMP_URL` | Optional RFC 3161 timestamp URL; defaults to DigiCert. |

When `SIGNING_PFX_BASE64` is absent the run writes a notice and the artifacts are unsigned. When
it is present but signing fails, the build fails instead of producing a mix of signed and unsigned
files under a "signed" claim. Current releases are unsigned, so SmartScreen may warn.

A signature proves which certificate signed the file and that the bytes were not changed after
signing. It does not prove the program is harmless, and the in-app updater does not read it; the
updater still verifies the published SHA256.

**Draft gate.** On a tag push the workflow creates a **draft** release with the setup, zip, and
`SHA256SUMS.txt`. It never publishes. The owner reviews the assets, the notes, and the signature
state, then publishes the draft:

```powershell
gh release view "v<version>"
gh release edit "v<version>" --draft=false
```

If the draft is wrong, delete the draft (it was never published) and rebuild from the same tag
only when the code is still correct. A code defect ships as a higher version; a published release
is immutable.

**Artifacts.** Every run also uploads the three assets to the Actions run for 14 days. That copy
is evidence for review, not a second release channel.

## Step 1 — Make the change

1. Create a branch if the change is large.
2. Implement the smallest coherent change.
3. Update or add comments only where the "why" is not obvious.
4. Delete replaced code; do not leave dead paths behind a flag.
5. Build and run the affected flow.
6. Commit the code and its tests/docs separately where practical.

## Step 2 — Update documentation

Every user-visible change needs a documentation pass:

| Change | Update |
| --- | --- |
| New/changed screen or flow | `README.md` scope and deferred work, `docs/architecture.md` flow, screenshots if visible |
| New/changed service or file | `docs/code-map.md` |
| Credential, logging, or transport change | `docs/security-privacy.md` |
| Version or packaging change | this file and `README.md` |
| Removed feature | README "Not in this beta", architecture, code map |
| Deferred feature | README "Not in this beta", release notes |

If the change alters a design decision (for example, a new retry policy), record the reason in
the relevant doc, not only in the commit message.

## Step 3 — Bump the version

For a new release:

1. Edit `<Version>` in `src/SvuSessionsLauncher/SvuSessionsLauncher.csproj`.
2. Edit the bold version line in `README.md`.
3. Add or update release notes (see the template below).
4. Commit the bump as `release(version): <version>`, or let the feature commit that introduces the
   version carry it. Never hide the bump inside an unrelated fix.

For a documentation-only change that does not alter the binary, do not bump the version and do
not publish a new asset. Push the docs and update the existing release notes only if the release
text is now wrong.

## Step 4 — Build and package (manual fallback)

The automated workflow is the primary path. Use these manual commands when Actions is unavailable
or when you need a local rebuild for verification; both paths use the same scripts.

```powershell
.\build-installer.ps1
```

If the launcher is running, its files lock the normal `bin` output. Redirect the build without
touching the app:

```powershell
.\build-installer.ps1 -ArtifactsPath (Join-Path $PWD 'tmp\release-artifacts')
```

`-ArtifactsPath` is passed to `dotnet publish`, and the script looks for the x86
`SvuVoiceHelper` output under the redirected layout. It is a build convenience, not a packaging
change: the assets still go to `dist\`.

This is the release path because it produces both assets from one staged build. It:

- runs `build-release.ps1` to publish the launcher framework-dependently for `win-x64`,
- copies the x86 `SvuVoiceHelper` output that `dotnet publish` does not pick up,
- removes XML docs, debug symbols, arm64/x86 WebView2 runtimes, the WinForms WebView2 assembly,
  and any local WebView2 profile,
- writes a short `README.txt` with requirements and run instructions,
- zips the staged app to `dist\SVU-Sessions-Launcher-<version>-win-x64.zip`,
- derives the four-part installer file version with `build-version.ps1`,
- compiles `installer\SvuSessionsLauncher.iss` with Inno Setup into
  `dist\SVU-Sessions-Launcher-<version>-win-x64-setup.exe`,
- signs the launcher, helper, and setup when `SVU_SIGN_PFX` is configured, and leaves them unsigned
  otherwise,
- writes both SHA256 values to `dist\SHA256SUMS.txt` and prints them.

The installer is per-user (`PrivilegesRequired=lowest`), installs under
`%LOCALAPPDATA%\Programs\SVU Sessions Launcher`, creates Start Menu shortcuts and an uninstaller,
and can optionally create a desktop shortcut. It checks the .NET 10 Desktop Runtime (x64) and
WebView2 before installing, and warns about the optional x86 runtime and TrueSpeech codec. It
does not download or install runtimes silently.

The wizard has no license or terms page. A static "Before you install" page lists the
requirements without a read-only text box, and the MIT license is installed as `LICENSE` in the
app folder.

The setup is compiled into `%TEMP%\opencode\svu-setup-out` and then moved into `dist`. Antivirus
scanners often lock a setup file that was just executed, and Inno cannot update resources in a
locked file.

Record both hashes. They go in the release notes and `SHA256SUMS.txt`.

Use `.\build-release.ps1` alone only when you need the portable zip without the installer.

## Update contract

Installed copies adopt a release through the in-app updater, so every publish must keep this
contract:

- The tag is a newer semantic version than the running build (`v3.0.0-beta.2` beats
  `3.0.0-beta.1`). A published version is immutable; a code change ships as a higher version.
- The release has `SVU-Sessions-Launcher-<version>-win-x64-setup.exe` and `SHA256SUMS.txt`.
  `build-installer.ps1` writes both; `SHA256SUMS.txt` must contain the setup's line in the
  `SHA256  <hash>  <name>` form. Without both assets the banner stays a "View release" link.
- The installer keeps the fixed `AppId` (`{139FD741-0EB5-468B-BD78-641B5891DD0E}`) so an upgrade
  replaces the existing per-user install instead of creating a second one.
- The installer keeps `CloseApplications=yes`, `RestartApplications=no`, and the `ShouldRelaunch`
  entry that starts the new build when setup is called with `/RELAUNCH=1`. The updater passes
  `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RELAUNCH=1`.
- New features and addon files ship inside the same setup's `[Files]` section. Do not invent a
  second package or a side-by-side updater without a new decision; Inno copies new files and
  replaces changed ones on upgrade.
- Current releases are not code-signed. The workflow can sign the launcher, helper, and setup when
  the signing secrets exist, but the updater does not read Authenticode; it trusts GitHub TLS plus
  the published SHA256. A release that omits or mismatches `SHA256SUMS.txt` is uninstallable in
  place by design either way. Signing is a separate publisher-identity signal, not a safety
  guarantee.

After publishing, verify the feed from an older build: the checker must select the new tag, the
download must match the published digest, and "Restart and update" must relaunch the new version.
A local feed can exercise the download path, but the real upgrade needs an installed older build.

## Step 5 — Verify the artifacts

Do not publish the first files that appear. Check the zip:

- [ ] The zip opens and contains `SvuSessionsLauncher.exe`, `SvuVoiceHelper.exe`, the WPF
      dependencies, `README.txt`, and `LICENSE`.
- [ ] No `.pdb`, no XML documentation, no `runtimes\win-arm64`, no `runtimes\win-x86`, no
      `SvuSessionsLauncher.exe.WebView2` profile.
- [ ] Extract to a clean folder and launch. Sign-in renders, the studio opens, a session can be
      joined if test credentials are available.
- [ ] The SHA256 printed by the script matches `Get-FileHash` on the zip.
- [ ] The zip size is in the expected range (roughly 1.3 MB for the current lean build; a large
      jump usually means a runtime or docs folder slipped in).

Check the installer:

- [ ] `Get-FileHash` on the setup matches `dist\SHA256SUMS.txt`.
- [ ] The setup's file properties show the derived four-part version, not the previous release:
      `(Get-Item $setup).VersionInfo.FileVersion`.
- [ ] A silent install into a temporary folder works, and the app files land at the install root
      rather than a nested `app` folder:

  ```powershell
  $setup = (Resolve-Path 'dist\SVU-Sessions-Launcher-<version>-win-x64-setup.exe').Path
  $dir = Join-Path $env:TEMP 'opencode\svu-installer-test'
  if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
  $p = Start-Process $setup -ArgumentList @(
    '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/NOICONS',"/DIR=$dir"
  ) -Wait -PassThru
  $p.ExitCode
  Test-Path (Join-Path $dir 'SvuSessionsLauncher.exe')
  ```

- [ ] Uninstalling runs `unins000.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART`, removes the
      install folder and the Start Menu folder, and removes the uninstall registry key at
      `HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{139FD741-0EB5-468B-BD78-641B5891DD0E}_is1`.
- [ ] A normal interactive install shows the "Before you install" page and creates the Start
      Menu entry.
- [ ] An upgrade over the previous beta at the same install root replaces the files and updates
      the uninstall version. A silent run with `/RELAUNCH=1` starts the new build after setup
      exits.
- [ ] The installer does not request elevation and does not install runtimes itself.

## Step 6 — Tag and push the verified line

The approved fixes are already commits on `main`; do not create a catch-all release commit now.
Check the line first:

```powershell
git status --short          # only intentional files
git log --oneline origin/main..main
```

Tag the final verified commit and push only `main` and that tag:

```powershell
$version = '3.0.0-beta.2'
git tag -a "v$version" -m "SVU Sessions Launcher $version"
git push origin main
git push origin "v$version"
```

Use an annotated tag. The tag points at the source that produced the published artifacts. Pushing
the tag starts the release workflow; wait for it to finish and review the draft it creates. Do not
run the manual publish command below for a tag that already has a draft.

If a documentation-only commit follows the build, either tag that commit after confirming the
build copied none of the changed files, or rebuild from the tag and re-verify.

Never push with `--tags`; it publishes every local tag, including private ones. Push the one tag
by name.

### Do not replace a published beta

A published beta is immutable. If a package has a defect, fix it and publish the next beta with a
higher version; do not delete the old release or overwrite its assets. The updater and Inno treat
the version as the identity of the build, and an old download must keep the bytes its notes
describe.

Only a security or integrity emergency may justify replacing an asset. That needs the owner's
explicit approval and a recorded decision, and the notes must say what was replaced and why.

## Step 7 — Publish the GitHub release

When the workflow created a draft, review it and publish it with
`gh release edit "v<version>" --draft=false`. The `gh release create` command below is the manual
fallback; do not run it for a tag that already has a draft.

Write the notes to a file so they can be reviewed before publishing. The repository keeps the
final text under `docs/releases/`; the template is at the end of this file.

### Summary page, extended notes

The published release body is a short summary, the same shape as the README: the release
intro, one grouped line per changed area, the download and requirement notes, and links to the
long form. Keep the full fix list, inherited constraints, and scope boundaries in
`docs/releases/<version>-details.md`. The summary file, `docs/releases/<version>.md`, is the
`--notes-file` source and links the details file with an absolute
`https://github.com/.../blob/main/...` URL: release notes are not repository content, so a
relative link breaks on the release page. When the release body is edited, run
`gh release edit <tag> --notes-file ...` in the same change or the page and the file drift.
`3.0.0-beta.1` follows this split.

A short form:

```markdown
## SVU Sessions Launcher <version>

Beta software. The main flows work; bugs are expected.

### Changes
- ...

### Fixes
- ...

### Security and privacy
- ...

### Inherited constraints
- Linktivity session traffic is not TLS; this is a vendor protocol limitation.
- The recordings page is served over plain HTTP.
- Tutor voice requires the TrueSpeech ACM codec.

### Not in this beta
- Tutor and host mode; the 2017 client had it, the host flow needs a rebuild.
- Student voice; the microphone stays off while audio transfer and sharing are split and the
  university's backend behavior is understood.
- Notifications and private messaging.

### Requirements
- Windows 10/11 x64
- .NET 10 Desktop Runtime (x64)
- .NET 10 Runtime (x86) for tutor voice
- Microsoft Edge WebView2 Runtime
- TrueSpeech ACM codec for tutor voice

### Assets
- `SVU-Sessions-Launcher-<version>-win-x64-setup.exe`
- `SVU-Sessions-Launcher-<version>-win-x64.zip`
- `SHA256SUMS.txt`
```

Publish a new release with both assets and the checksum file:

```powershell
$version = '3.0.0-beta.2'
gh release create "v$version" `
  ".\dist\SVU-Sessions-Launcher-$version-win-x64-setup.exe" `
  ".\dist\SVU-Sessions-Launcher-$version-win-x64.zip" `
  ".\dist\SHA256SUMS.txt" `
  --title "SVU Sessions Launcher $version" `
  --notes-file ".\docs\releases\$version.md"
```

### Beta visibility

By default GitHub hides releases marked as prerelease from the repository sidebar and from
`releases/latest`, even though the release page itself exists. This project keeps beta status in
the title and the first paragraph of the notes, but publishes the release without the prerelease
flag so students can find it. Do not add `--prerelease` unless there is a reason to hide the
build. Verify with:

```powershell
gh api repos/qusielh/svu-sessions-launcher/releases/latest --jq '{tag_name, isPrerelease, isDraft}'
```

For a stable release, use the same flow and remove "beta" from the title.

### Security emergency only

Replacing an asset is the exception above. It needs the owner's explicit approval and a recorded
decision; use `gh release upload <tag> <assets> --clobber` and state the old and new hashes and the
reason in the notes. Do not do this for a normal bug fix.

## Step 8 — Verify the published release

- [ ] The release page shows the correct title, tag, notes, and both assets.
- [ ] The release is visible: `releases/latest` returns it and the repository sidebar shows it.
      A `404` from the latest endpoint usually means the release is marked prerelease or draft.
- [ ] The setup and zip download, and their SHA256 values match `SHA256SUMS.txt`; the details
      file lists the same values.
- [ ] The release feed selects the new tag from an older build (when one exists), and the checker
      finds both the setup and `SHA256SUMS.txt` for it.
- [ ] The installer publishes the expected version and does not request elevation.
- [ ] The extracted zip launches on a machine with only the documented runtimes.
- [ ] README images render on GitHub (relative `docs/images/...` paths, committed files). Release
      notes may use a `raw.githubusercontent.com` URL because they are not repository content.
- [ ] The README download link points at the new release.
- [ ] The new release is published and the older releases remain available. `gh release list`
      shows the new tag and the previous ones; no published tag was deleted or retagged.
- [ ] No credentials, logs, or personal data are attached to the release.

## Patch workflow (after stable)

For a small fix:

1. Branch from `main` (or work on `main` if trivial).
2. Fix, build, and test the exact flow.
3. Add a regression note to the release notes and, if the behaviour was documented, update the
   doc.
4. Bump the patch version (`3.0.1`).
5. Run the same package and verification steps.
6. Tag `v3.0.1`, publish a normal (non-prerelease) release.
7. If the fix is security-sensitive, publish the release before describing the exploit in
   detail, and avoid attaching user data.

## Rollback

- **Bad draft:** delete the draft; it was never published. Rebuild from the same tag only when the
  code is still correct, otherwise fix forward with a higher version.
- **Bad release:** publish the next beta with the fix. Do not delete or retag a published release;
  users, caches, and the update feed may already reference it.
- **Bad local change:** use `git revert <commit>` on `main` and publish the next beta. Keep the
  history honest rather than force-pushing a shared branch.

## Release notes template

Keep a file per release under `docs/releases/` if the notes are long enough to review. The pair
is `<version>.md` for the summary page and `<version>-details.md` for the extended record. The
summary is the source for `gh release create --notes-file`, and it stays in the repository as a
record; the details file is linked from the summary.

```markdown
# 3.0.0-beta.N

## Highlights
- ...

## Fixes
- ...

## Security and privacy
- ...

## Inherited constraints
- ...

## Not in this beta
- ...

## Requirements
- ...

## Assets
- `SVU-Sessions-Launcher-<version>-win-x64-setup.exe`
- `SVU-Sessions-Launcher-<version>-win-x64.zip`
- `SHA256SUMS.txt`
```

## What not to do

- Do not land a batch of approved fixes as one `Release <version>` commit. Each fix is its own
  commit; the release is a tag on that line.
- Do not publish a zip or setup that was not produced by `build-installer.ps1` (or
  `build-release.ps1` for the zip alone) from the tagged source.
- Do not tag before the version commit and release notes are on `main`; the workflow rejects a tag
  that is not on the public line or does not match `<Version>`.
- Do not let the workflow publish by itself. It creates a draft; publishing is a human review
  step.
- Do not create a tag to test the workflow. Use a `workflow_dispatch` run, which builds and uploads
  artifacts without creating a release.
- Do not call a build signed when the signing secrets were absent. The workflow prints the unsigned
  state, and the release notes must say the same.
- Do not reuse a published version for different code or assets. Every change ships as a new,
  higher beta.
- Do not run `git add -A` or `git push --tags`; both can publish files or tags that were never
  reviewed.
- Do not push a private development branch, its audit documents, or an account identifier to the
  public repository.
- Do not hide a beta from `releases/latest` by reflex; this project publishes betas without the
  prerelease flag so students can find them, and states beta status in the title and notes.
- Do not commit `settings.json`, `credentials.dat`, `error.log`, `responses/`, `catalog.json`,
  `bin/`, `obj/`, or `dist/`.
- Do not fake screenshots or edit the UI in an image editor. Capture the real app, blur only
  what must be blurred, and keep the caption honest.
- Do not call a deliberately deferred feature a limitation. Limitations are constraints inherited
  from the university or vendor; deferred work is a scope decision.
- Do not publish a timing claim without the measured action and conditions. Compare join to join,
  not app startup to join.
- Do not describe a transport as encrypted when it is the vendor's fixed handshake. State the
  limitation.
- Do not leave the launcher running after a test session; close it and confirm no GUI windows
  remain.
