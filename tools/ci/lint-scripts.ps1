<#
.SYNOPSIS
    Fails when PSScriptAnalyzer finds a Warning or an Error in a PowerShell file.

.DESCRIPTION
    The scripts in this folder decide whether a pull request passes, so PowerShell is
    linted like the C# code. Every default rule runs; PSScriptAnalyzerSettings.psd1
    is the place to change that. Fix a finding. A suppression (SuppressMessage) fails
    without a Justification, and is listed in the log with it.

    Run it locally from the repository root with PowerShell 7:
        pwsh -File tools/ci/lint-scripts.ps1

.PARAMETER Path
    The folder to lint, subfolders included. Without it, every PowerShell file of the
    repository that git tracks.
#>
#Requires -Version 7.4
[CmdletBinding()]
param(
    [string] $Path
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

& "$PSScriptRoot/import-module.ps1" -Name PSScriptAnalyzer -Version 1.25.0

$extensions = '.ps1', '.psm1', '.psd1'
if ($Path) {
    $files = @(Get-ChildItem -LiteralPath $Path -Recurse -File | Where-Object { $_.Extension -in $extensions })
}
else {
    # Tracked files only: build output and restored packages hold scripts of others.
    $root = Join-Path $PSScriptRoot '../..'
    # -z: git quotes a name outside ASCII otherwise, and the quote hides its extension.
    $previousEncoding = [Console]::OutputEncoding
    try {
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $tracked = (git -C $root ls-files -z) -split "`0"
    }
    finally {
        [Console]::OutputEncoding = $previousEncoding
    }
    if ($LASTEXITCODE -ne 0) {
        Write-Output "::error::git ls-files failed with exit code $LASTEXITCODE."
        exit 1
    }
    $files = @($tracked | Where-Object { [IO.Path]::GetExtension($_) -in $extensions } | ForEach-Object { Get-Item -LiteralPath (Join-Path $root $_) })
}

# Nothing to lint is a wrong path, not a clean result.
if ($files.Count -eq 0) {
    Write-Output "::error::No PowerShell files to lint."
    exit 1
}

$problems = 0
foreach ($file in $files) {
    Write-Output "Linting $($file.FullName)"

    # The analyzer hides what a SuppressMessage attribute covers, so read the attributes.
    $syntax = [Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref] $null, [ref] $null)
    $unjustified = 0
    $suppressions = $syntax.FindAll({
            $args[0] -is [Management.Automation.Language.AttributeAst] -and
            $args[0].TypeName.Name -match '(^|\.)SuppressMessage(Attribute)?$'
        }, $true)
    foreach ($suppression in $suppressions) {
        $justification = $suppression.NamedArguments | Where-Object { $_.ArgumentName -eq 'Justification' }
        # Only text is a reason: $null or a bare Justification is not.
        $reason = if ($justification -and $justification.Argument -is [Management.Automation.Language.StringConstantExpressionAst]) {
            $justification.Argument.Value.Trim()
        }
        $place = "$($file.FullName):$($suppression.Extent.StartLineNumber)"
        if ($reason) {
            Write-Output "$place suppresses $($suppression.PositionalArguments[0]): $reason"
        }
        else {
            Write-Output "$place suppresses a rule without a Justification."
            $unjustified++
        }
    }
    if ($unjustified -gt 0) {
        # The analyzer stops with an error of its own on a reason that is not text.
        $problems += $unjustified
        continue
    }

    # Everything above Information fails. A script that does not parse is reported with
    # its own severity, ParseError, which a filter on Warning and Error would hide.
    $findings = @(
        # -Path reads brackets in a file name as a wildcard and then finds no file.
        Invoke-ScriptAnalyzer -Path ([WildcardPattern]::Escape($file.FullName)) -Settings "$PSScriptRoot/PSScriptAnalyzerSettings.psd1" |
            Where-Object { "$($_.Severity)" -ne 'Information' }
    )
    foreach ($finding in $findings) {
        Write-Output "$($file.FullName):$($finding.Line) $($finding.Severity) $($finding.RuleName): $($finding.Message)"
        $problems++
    }
}

if ($problems -gt 0) {
    Write-Output "::error::The PowerShell lint found $problems problem(s)."
    exit 1
}
Write-Output "The PowerShell lint found no problems in $($files.Count) file(s)."
