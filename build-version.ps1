# Converts the project's semantic version into the four-part numeric version
# Inno Setup needs for VersionInfoVersion. Dot-source this file to reuse the
# function in tests; build-installer.ps1 is the only production caller.
#
# Mapping:
#   3.0.0-beta.1 -> 3.0.0.1   (prerelease number becomes the fourth part)
#   3.0.1        -> 3.0.1.0
#   3.0          -> 3.0.0.0
#   3.0.0.4      -> 3.0.0.4   (an explicit fourth part wins)
#
# Inno rejects anything that is not four dot-separated 16-bit numbers, so an
# unparsable or out-of-range version fails the build instead of shipping stale
# file properties.

function ConvertTo-InnoFileVersion {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string] $Version
    )

    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw 'The project version is empty; cannot derive the installer file version.'
    }

    # Semver build metadata is not part of the file version.
    $trimmed = ($Version.Trim() -split '\+', 2)[0]
    $core, $prerelease = $trimmed -split '-', 2

    if ([string]::IsNullOrWhiteSpace($core)) {
        throw "The project version '$Version' has no numeric core."
    }

    $parts = $core.Split('.')
    if ($parts.Count -lt 1 -or $parts.Count -gt 4) {
        throw "The project version '$Version' must have one to four numeric parts."
    }

    $numbers = New-Object 'System.Collections.Generic.List[int]'
    foreach ($part in $parts) {
        $value = 0
        if (-not [int]::TryParse($part, [ref]$value)) {
            throw "The project version '$Version' has a non-numeric part '$part'."
        }

        $numbers.Add($value)
    }

    while ($numbers.Count -lt 3) {
        $numbers.Add(0)
    }

    if ($numbers.Count -eq 3) {
        $prereleaseNumber = 0
        if (-not [string]::IsNullOrWhiteSpace($prerelease)) {
            $digitMatches = [regex]::Matches($prerelease, '\d+')
            if ($digitMatches.Count -gt 0) {
                $prereleaseNumber = [int]$digitMatches[$digitMatches.Count - 1].Value
            }
        }

        $numbers.Add($prereleaseNumber)
    }

    foreach ($number in $numbers) {
        if ($number -lt 0 -or $number -gt 65535) {
            throw "The project version '$Version' produces '$number', which is outside Inno's 0-65535 range."
        }
    }

    return ($numbers -join '.')
}
