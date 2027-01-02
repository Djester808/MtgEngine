<#
.SYNOPSIS
    Fails when PSScriptAnalyzer finds a Warning or an Error in the CI scripts.

.DESCRIPTION
    The scripts in this folder decide whether a pull request passes, so they are
    linted like the C# code. Every default rule runs; PSScriptAnalyzerSettings.psd1
    is the place to change that. Fix a finding. A suppression in a script needs a
    comment that says why.

    Run it locally from the repository root with PowerShell 7:
        pwsh -File tools/ci/lint-scripts.ps1

.PARAMETER Path
    The folder to lint, subfolders included.
#>
#Requires -Version 7.4
[CmdletBinding()]
param(
    [string] $Path = $PSScriptRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

& "$PSScriptRoot/import-module.ps1" -Name PSScriptAnalyzer -Version 1.25.0

# A folder with nothing to lint is a wrong path, not a clean result.
$scripts = @(Get-ChildItem -LiteralPath $Path -Filter *.ps1 -Recurse -File)
if ($scripts.Count -eq 0) {
    Write-Output "::error::No PowerShell scripts under '$Path'."
    exit 1
}

# Everything above Information fails. A script that does not parse is reported with
# its own severity, ParseError, which a filter on Warning and Error would hide.
$findings = @(
    Invoke-ScriptAnalyzer -Path $Path -Recurse -Settings "$PSScriptRoot/PSScriptAnalyzerSettings.psd1" |
        Where-Object { "$($_.Severity)" -ne 'Information' }
)
foreach ($finding in $findings) {
    Write-Output "$($finding.ScriptPath):$($finding.Line) $($finding.Severity) $($finding.RuleName): $($finding.Message)"
}

if ($findings.Count -gt 0) {
    Write-Output "::error::PSScriptAnalyzer found $($findings.Count) problem(s)."
    exit 1
}
Write-Output "PSScriptAnalyzer found no problems in $($scripts.Count) script(s)."
