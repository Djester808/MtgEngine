<#
.SYNOPSIS
    Dot-sourced by the tests. Defines Invoke-CiScript, which runs a script of
    tools/ci the way a workflow step does.
#>

function Invoke-CiScript([string] $Name, [hashtable] $Parameters, [string] $Folder = "$PSScriptRoot/..") {
    # Returns what a workflow step shows: the exit code, the log and the job summary.
    $summaryFile = Join-Path $TestDrive "summary-$([guid]::NewGuid()).md"
    $previousSummary = $env:GITHUB_STEP_SUMMARY
    $env:GITHUB_STEP_SUMMARY = $summaryFile
    Set-Variable -Name LASTEXITCODE -Scope Global -Value 0
    try {
        $log = & "$Folder/$Name" @Parameters *>&1
        $exitCode = $LASTEXITCODE
    }
    catch {
        # An unhandled error ends a workflow step with exit code 1.
        $log = "unhandled error: $_"
        $exitCode = 1
    }
    finally {
        $env:GITHUB_STEP_SUMMARY = $previousSummary
    }

    [pscustomobject]@{
        ExitCode = $exitCode
        Log      = @($log | ForEach-Object { "$_" }) -join "`n"
        Summary  = if (Test-Path -LiteralPath $summaryFile) { Get-Content -LiteralPath $summaryFile -Raw } else { '' }
    }
}
