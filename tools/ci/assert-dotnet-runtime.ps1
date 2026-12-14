<#
.SYNOPSIS
    Fails unless the newest installed .NET runtime of the target major version is
    at least the given patch.

.DESCRIPTION
    An app or test host rolls forward to the newest installed patch of its major
    version, so the newest patch is the one that runs. A runtime below the floor
    carries a known vulnerability (CVE-2026-128145 affects Microsoft.NETCore.App
    10.0.0 to 10.0.15). global.json pins an SDK that ships a patched runtime;
    this check proves the runtime that actually runs meets the floor, so a
    loosened pin or a runner image change cannot slip an unpatched one through.

    Run it locally from the repository root:
        powershell -File tools/ci/assert-dotnet-runtime.ps1 -Minimum 10.0.16

.PARAMETER Minimum
    The lowest acceptable runtime version, for example 10.0.16. Its major version
    selects which installed runtimes are compared.

.PARAMETER Frameworks
    The shared frameworks that must meet the floor. The API runs on both.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [version] $Minimum,

    [string[]] $Frameworks = @('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$installed = dotnet --list-runtimes
if ($LASTEXITCODE -ne 0) {
    Write-Host "::error::dotnet --list-runtimes failed with exit code $LASTEXITCODE."
    exit 1
}

$failures = @()
foreach ($framework in $Frameworks) {
    # Lines look like "Microsoft.NETCore.App 10.0.16 [C:\...]". Previews carry a
    # suffix ("10.0.0-rc.2...") and are never a patched release, so they are ignored.
    $versions = @(
        foreach ($line in $installed) {
            if ($line -match "^$([regex]::Escape($framework)) (\d+\.\d+\.\d+) ") {
                $version = [version] $Matches[1]
                if ($version.Major -eq $Minimum.Major) { $version }
            }
        }
    )

    if ($versions.Count -eq 0) {
        $failures += "$framework $($Minimum.Major).x is not installed."
        continue
    }

    $newest = $versions | Sort-Object -Descending | Select-Object -First 1
    if ($newest -lt $Minimum) {
        $failures += "$framework $newest is below the required $Minimum."
    }
    else {
        Write-Host "$framework $newest meets the required $Minimum."
    }
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host $_ }
    Write-Host "::error::The .NET runtime is below the required floor $Minimum."
    exit 1
}
