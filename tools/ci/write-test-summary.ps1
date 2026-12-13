<#
.SYNOPSIS
    Writes the test totals and every skipped test, with its reason, to the CI job
    summary.

.DESCRIPTION
    Reads the TRX files `dotnet test --logger trx` writes. A skipped test passes
    the run silently, so tests that skip because a local-only asset is missing (the
    card corpus is not in git) would otherwise go unnoticed. The TRX counter for
    skipped tests reads 0 even when tests skip, so outcomes are counted from the
    individual results.

    The script reports; it does not gate on outcomes. `dotnet test` already fails
    the job on a failed test. It fails when there are no results to read: no TRX
    file, or TRX files that hold no tests. `dotnet test` exits 0 when discovery finds
    nothing, and a run that tested nothing must not pass.

.PARAMETER ResultsDirectory
    The directory passed to `dotnet test --results-directory`.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $ResultsDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Without the folder check, Get-ChildItem -Recurse on a missing path searches its
# parent for a child of that name, which on a drive root means the whole drive.
$files = @(
    if (Test-Path -LiteralPath $ResultsDirectory -PathType Container) {
        Get-ChildItem -LiteralPath $ResultsDirectory -Filter *.trx -Recurse
    }
)

$results = @()
foreach ($file in $files) {
    [xml] $trx = Get-Content -LiteralPath $file.FullName -Raw
    $namespace = New-Object System.Xml.XmlNamespaceManager $trx.NameTable
    $namespace.AddNamespace('t', $trx.DocumentElement.NamespaceURI)
    foreach ($node in $trx.SelectNodes('//t:Results/t:UnitTestResult', $namespace)) {
        $message = $node.SelectSingleNode('t:Output/t:ErrorInfo/t:Message', $namespace)
        # One line, and no raw angle brackets: the summary is Markdown that GitHub sanitises.
        $reason = if ($null -ne $message) { ($message.InnerText -replace '\s+', ' ').Trim() } else { '' }
        $results += [pscustomobject]@{
            Name    = $node.GetAttribute('testName')
            Outcome = $node.GetAttribute('outcome')
            Reason  = $reason.Replace('<', '&lt;').Replace('>', '&gt;')
        }
    }
}

if ($results.Count -eq 0) {
    Write-Host "::error::No test results under '$ResultsDirectory': no TRX file, or TRX files that hold no tests."
    exit 1
}

$skipped = @($results | Where-Object { $_.Outcome -eq 'NotExecuted' } | Sort-Object Name)
$passed = @($results | Where-Object { $_.Outcome -eq 'Passed' }).Count
$failed = @($results | Where-Object { $_.Outcome -eq 'Failed' }).Count
# Timeout, Aborted, Error and the rest: counted so the columns add up to the total.
$other = $results.Count - $passed - $failed - $skipped.Count

$lines = @(
    '## Tests', '',
    '| Total | Passed | Failed | Skipped | Other |',
    '|---|---|---|---|---|',
    "| $($results.Count) | $passed | $failed | $($skipped.Count) | $other |",
    ''
)
if ($skipped.Count -eq 0) {
    $lines += 'No tests were skipped.'
}
else {
    $lines += 'Skipped tests:'
    $lines += ''
    foreach ($test in $skipped) {
        $reason = if ($test.Reason) { $test.Reason } else { 'no reason given' }
        $lines += "- ``$($test.Name)``: $reason"
    }
}

$lines | ForEach-Object { Write-Host $_ }
if ($env:GITHUB_STEP_SUMMARY) {
    $lines | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}
