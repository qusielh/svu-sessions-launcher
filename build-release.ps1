# Builds the framework-dependent Windows release zip.
# Usage: .\build-release.ps1
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $OutputDir = (Join-Path $PSScriptRoot 'dist'),
    [string] $StageDir,
    # Redirect bin/obj so a running launcher cannot lock the release build.
    [string] $ArtifactsPath
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'src\SvuSessionsLauncher\SvuSessionsLauncher.csproj'
$version = ([xml](Get-Content -Raw $project)).Project.PropertyGroup.Version |
    Where-Object { $_ } |
    Select-Object -First 1

if (-not $version) {
    throw 'Could not read <Version> from the launcher project.'
}

$keepStage = -not [string]::IsNullOrWhiteSpace($StageDir)
if (-not $keepStage) {
    $StageDir = Join-Path ([System.IO.Path]::GetTempPath()) ('svu-release-' + [guid]::NewGuid().ToString('N'))
}

$stage = $StageDir
if (Test-Path $stage) {
    Remove-Item $stage -Recurse -Force
}

$app = Join-Path $stage 'app'
New-Item -ItemType Directory -Path $app -Force | Out-Null

try {
    $publishArgs = @(
        $project, '-c', $Configuration, '--nologo', '-o', $app,
        '-p:IncludeSourceRevisionInInformationalVersion=false'
    )
    if (-not [string]::IsNullOrWhiteSpace($ArtifactsPath)) {
        $publishArgs += @('--artifacts-path', $ArtifactsPath)
    }

    dotnet publish @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    # The voice helper is built separately for x86; the publish target does not pick it up.
    # A redirected artifacts path uses a layout that depends on the SDK's naming, so find
    # the newest helper executable instead of guessing one folder name.
    $bin = Join-Path $root "src\SvuSessionsLauncher\bin\$Configuration\net10.0-windows"
    if (-not [string]::IsNullOrWhiteSpace($ArtifactsPath)) {
        $helperRoot = Join-Path $ArtifactsPath 'bin\SvuVoiceHelper'
        $redirected = Get-ChildItem $helperRoot -Recurse -Filter 'SvuVoiceHelper.exe' -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending |
            Select-Object -First 1
        if ($redirected) {
            $bin = $redirected.Directory.FullName
        }
    }

    $helper = Get-ChildItem $bin -Filter 'SvuVoiceHelper.*' -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -ne '.xml' }
    if (-not $helper) {
        throw "SvuVoiceHelper was not found under $bin. Build the solution before packaging."
    }

    $helper | Copy-Item -Destination $app -Force

    # WebView2 ships docs and native loaders for every platform. Keep only what win-x64 uses.
    # Debug symbols are build artifacts; the release is lean and has no use for them.
    Get-ChildItem $app -Filter '*.xml' -File | Remove-Item -Force
    Get-ChildItem $app -Filter '*.pdb' -File | Remove-Item -Force
    Remove-Item (Join-Path $app 'runtimes\win-arm64') -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $app 'runtimes\win-x86') -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $app 'Microsoft.Web.WebView2.WinForms.dll') -Force -ErrorAction SilentlyContinue

    # Remove a WebView2 profile left by a previous local run.
    Remove-Item (Join-Path $app 'SvuSessionsLauncher.exe.WebView2') -Recurse -Force -ErrorAction SilentlyContinue

    $releaseReadme = @"
SVU Sessions Launcher $version
$('=' * ("SVU Sessions Launcher $version".Length))

Beta software. The main flows work, but bugs are expected. Feedback:
https://github.com/qusielh/svu-sessions-launcher/issues

Requirements
------------
- Windows 10 or 11 (64-bit)
- Microsoft Edge WebView2 Runtime
- .NET 10 Desktop Runtime (x64)
- .NET 10 Runtime (x86) for tutor voice playback
- TrueSpeech ACM codec for tutor voice playback

Download the .NET 10 runtimes from:
https://dotnet.microsoft.com/download/dotnet/10.0

Run
---
Start SvuSessionsLauncher.exe.

Notes
-----
- The launcher is unofficial and not endorsed by SVU.
- Student accounts only; tutor and host accounts are blocked in this beta.
- App state and logs live under %APPDATA%\SVU Sessions Launcher.
- MIT licensed. See LICENSE.
"@
    Set-Content -Path (Join-Path $app 'README.txt') -Value $releaseReadme -Encoding UTF8
    Copy-Item (Join-Path $root 'LICENSE') (Join-Path $app 'LICENSE') -Force

    # Sign before zipping so the portable copy and the copy Inno embeds are the
    # same signed bytes. Signing is a no-op when no certificate is configured.
    . (Join-Path $root 'build-signing.ps1')
    $signing = Get-SvuSigningContext
    Invoke-SvuCodeSigning -Context $signing -Files @(
        (Join-Path $app 'SvuSessionsLauncher.exe'),
        (Join-Path $app 'SvuSessionsLauncher.dll'),
        (Join-Path $app 'SvuVoiceHelper.exe'),
        (Join-Path $app 'SvuVoiceHelper.dll')
    )

    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
    $zip = Join-Path $OutputDir "SVU-Sessions-Launcher-$version-win-x64.zip"
    if (Test-Path $zip) {
        Remove-Item $zip -Force
    }

    Compress-Archive -Path (Join-Path $app '*') -DestinationPath $zip -CompressionLevel Optimal

    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash
    $sums = Join-Path $OutputDir 'SHA256SUMS.txt'
    "SHA256  $hash  $([System.IO.Path]::GetFileName($zip))" |
        Set-Content -Path $sums -Encoding ASCII

    Write-Host "Created $zip"
    Write-Host "SHA256  $hash"
    if ($keepStage) {
        Write-Host "Staged app: $app"
    }
}
finally {
    if (-not $keepStage) {
        Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}
