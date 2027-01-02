BeforeAll {
    . "$PSScriptRoot/Invoke-CiScript.ps1"

    function Write-Trx([string] $Folder, [string] $Results, [string] $File = 'run.trx') {
        $null = [IO.Directory]::CreateDirectory($Folder)
        # The skipped counter reads 0 even when tests skip, as in a real file.
        Set-Content -LiteralPath (Join-Path $Folder $File) -Value @"
<?xml version="1.0" encoding="utf-8"?>
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>$Results</Results>
  <ResultSummary><Counters total="0" notExecuted="0" /></ResultSummary>
</TestRun>
"@
    }

    function Invoke-Summary([string] $Folder) {
        Invoke-CiScript 'write-test-summary.ps1' @{ ResultsDirectory = $Folder }
    }

    $script:passed = '<UnitTestResult testName="Passes" outcome="Passed" />'
}

Describe 'write-test-summary.ps1' {
    BeforeEach {
        $script:folder = Join-Path $TestDrive ([guid]::NewGuid())
    }

    It 'counts every outcome over all TRX files, subfolders included' {
        Write-Trx $folder "$passed$passed$passed<UnitTestResult testName='Breaks' outcome='Failed' /><UnitTestResult testName='Hangs' outcome='Timeout' />"
        Write-Trx "$folder/other" "$passed<UnitTestResult testName='Waits' outcome='NotExecuted' /><UnitTestResult testName='Rests' outcome='NotExecuted' />"

        $result = Invoke-Summary $folder

        $result.ExitCode | Should -Be 0 -Because $result.Log
        $result.Summary | Should -Match '\| Total \| Passed \| Failed \| Skipped \| Other \|'
        $result.Summary | Should -Match '\| 8 \| 4 \| 1 \| 2 \| 1 \|'
        $result.Log | Should -Match '\| 8 \| 4 \| 1 \| 2 \| 1 \|'
    }

    It 'lists a skipped test with its reason on one line, without raw angle brackets' {
        Write-Trx $folder @'
<UnitTestResult testName="Waits" outcome="NotExecuted"><Output><ErrorInfo><Message>needs the
   &lt;corpus&gt; file</Message></ErrorInfo></Output></UnitTestResult>
<UnitTestResult testName="Rests" outcome="NotExecuted" />
'@

        $result = Invoke-Summary $folder

        $result.Summary | Should -Match ([regex]::Escape('- `Waits`: needs the &lt;corpus&gt; file'))
        $result.Summary | Should -Match ([regex]::Escape('- `Rests`: no reason given'))
    }

    It 'says so when no test was skipped' {
        Write-Trx $folder $passed

        (Invoke-Summary $folder).Summary | Should -Match 'No tests were skipped\.'
    }

    It 'reads a folder whose path holds brackets' {
        Write-Trx "$folder/results [1]" $passed

        $result = Invoke-Summary "$folder/results [1]"

        $result.ExitCode | Should -Be 0 -Because $result.Log
        $result.Summary | Should -Match '\| 1 \| 1 \| 0 \| 0 \| 0 \|'
    }

    It 'fails on an empty folder' {
        $null = [IO.Directory]::CreateDirectory($folder)

        $result = Invoke-Summary $folder

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match '::error::No test results under'
    }

    It 'fails on TRX files that hold no tests' {
        Write-Trx $folder ''

        $result = Invoke-Summary $folder

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match '::error::No test results under'
    }

    It 'fails on a cut-off TRX file, even next to a complete one' {
        Write-Trx $folder $passed
        Set-Content -LiteralPath "$folder/cut.trx" -Value '<?xml version="1.0"?><TestRun><Results><UnitTestResult testName="Pas'

        $result = Invoke-Summary $folder

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match '(?s)Cannot convert value .* to type "System\.Xml\.XmlDocument"'
    }

    It 'fails on a missing folder without searching its parent' {
        # Get-ChildItem -Recurse on a missing path looks for that name below the parent.
        Write-Trx "$folder/elsewhere/TestResults" $passed

        $result = Invoke-Summary "$folder/TestResults"

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match '::error::No test results under'
    }
}
