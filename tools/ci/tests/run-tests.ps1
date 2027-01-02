<#
.SYNOPSIS
    Runs the Pester tests of the CI scripts.

.DESCRIPTION
    Fails on a failed test, on a test file that does not load, and when no test ran.

    Run it locally from the repository root with PowerShell 7:
        pwsh -File tools/ci/tests/run-tests.ps1

.PARAMETER Path
    The folder that holds the test files.
#>
#Requires -Version 7.4
[CmdletBinding()]
param(
    [string] $Path = $PSScriptRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

& "$PSScriptRoot/../import-module.ps1" -Name Pester -Version 5.9.0

$configuration = New-PesterConfiguration
$configuration.Run.Path = $Path
$configuration.Run.PassThru = $true
$configuration.Output.Verbosity = 'Detailed'

$run = Invoke-Pester -Configuration $configuration
if ($run.Result -ne 'Passed' -or $run.PassedCount -eq 0 -or $run.PassedCount -ne $run.TotalCount) {
    Write-Output "::error::CI script tests: $($run.PassedCount) of $($run.TotalCount) passed."
    exit 1
}
