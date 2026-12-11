# Optional Authenticode signing shared by build-release.ps1 and build-installer.ps1.
#
# Signing is off unless SVU_SIGN_PFX names a certificate file. When it is set,
# every requested file must sign successfully or the build fails: a release must
# never be labeled signed while carrying unsigned bytes.
#
# Environment:
#   SVU_SIGN_PFX           Path to a .pfx file. Absent or empty means unsigned.
#   SVU_SIGN_PFX_PASSWORD  Password for the .pfx. May be empty for an unprotected file.
#   SVU_SIGN_TIMESTAMP_URL RFC 3161 timestamp URL; defaults to DigiCert.
#
# A signature proves which certificate signed the file and that the bytes were
# not changed after signing. It does not prove the program is harmless, and the
# in-app updater does not read the signature; it still verifies the published
# SHA256. Do not describe signing as a safety guarantee.

function Get-SvuSigningContext {
    [CmdletBinding()]
    param()

    $pfx = $env:SVU_SIGN_PFX
    if ([string]::IsNullOrWhiteSpace($pfx)) {
        return $null
    }
    if (-not (Test-Path -LiteralPath $pfx -PathType Leaf)) {
        throw "SVU_SIGN_PFX is set but '$pfx' does not exist."
    }

    $signTool = Get-Command 'signtool.exe' -ErrorAction SilentlyContinue |
        Select-Object -First 1 -ExpandProperty Source
    if (-not $signTool) {
        $candidates = @()
        $kitRoots = @()
        if (${env:ProgramFiles(x86)}) {
            $kitRoots += Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
        }
        if ($env:ProgramFiles) {
            $kitRoots += Join-Path $env:ProgramFiles 'Windows Kits\10\bin'
        }
        foreach ($kitRoot in $kitRoots) {
            if (-not (Test-Path -LiteralPath $kitRoot)) {
                continue
            }
            $candidates += Get-ChildItem $kitRoot -Recurse -Filter 'signtool.exe' -File -ErrorAction SilentlyContinue |
                Where-Object { $_.DirectoryName -match '\\x64$' } |
                Sort-Object FullName -Descending |
                Select-Object -First 1 -ExpandProperty FullName
        }
        $signTool = $candidates | Select-Object -First 1
    }
    if (-not $signTool) {
        throw 'Signing was requested (SVU_SIGN_PFX is set) but signtool.exe was not found. Install the Windows SDK.'
    }

    $timestamp = $env:SVU_SIGN_TIMESTAMP_URL
    if ([string]::IsNullOrWhiteSpace($timestamp)) {
        $timestamp = 'http://timestamp.digicert.com'
    }

    [pscustomobject]@{
        SignTool     = $signTool
        Pfx          = (Resolve-Path -LiteralPath $pfx).Path
        Password     = $env:SVU_SIGN_PFX_PASSWORD
        TimestampUrl = $timestamp
    }
}

function Invoke-SvuCodeSigning {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [AllowNull()]
        $Context,
        [Parameter(Mandatory = $true)]
        [string[]] $Files
    )

    if (-not $Context) {
        Write-Host 'Code signing skipped: SVU_SIGN_PFX is not set; these artifacts are unsigned.'
        return
    }

    foreach ($file in $Files) {
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
            throw "Cannot sign '$file': the file does not exist."
        }

        $arguments = @(
            'sign', '/fd', 'SHA256', '/f', $Context.Pfx,
            '/tr', $Context.TimestampUrl, '/td', 'SHA256'
        )
        if (-not [string]::IsNullOrEmpty($Context.Password)) {
            $arguments += @('/p', $Context.Password)
        }
        $arguments += $file

        & $Context.SignTool @arguments
        if ($LASTEXITCODE -ne 0) {
            throw "signtool failed with exit code $LASTEXITCODE for '$file'."
        }
    }
}
