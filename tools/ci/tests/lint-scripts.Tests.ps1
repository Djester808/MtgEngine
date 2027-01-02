BeforeAll {
    . "$PSScriptRoot/Invoke-CiScript.ps1"

    function Invoke-Lint([string] $Code) {
        # Linted in a subfolder, so the gate must recurse to see it.
        $folder = Join-Path $TestDrive ([guid]::NewGuid())
        $null = [IO.Directory]::CreateDirectory("$folder/nested")
        if ($Code) { Set-Content -LiteralPath "$folder/nested/sample.ps1" -Value $Code }
        Invoke-CiScript 'lint-scripts.ps1' @{ Path = $folder }
    }
}

Describe 'lint-scripts.ps1' {
    It 'passes a script without findings' {
        $result = Invoke-Lint "Write-Output 'fine'"

        $result.ExitCode | Should -Be 0 -Because $result.Log
        $result.Log | Should -Match 'found no problems in 1 script\(s\)'
    }

    It 'fails on <Severity>' -ForEach @(
        @{ Severity = 'a Warning'; Code = "Write-Host 'seen by nobody'"; Finding = 'Warning PSAvoidUsingWriteHost' }
        @{ Severity = 'an Error'; Code = "Get-Date -ComputerName 'fixed-name'"; Finding = 'Error PSAvoidUsingComputerNameHardcoded' }
        @{ Severity = 'a script that does not parse'; Code = 'if ('; Finding = 'ParseError' }
    ) {
        $result = Invoke-Lint $Code

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match "sample\.ps1:1 $Finding"
        $result.Log | Should -Match '::error::PSScriptAnalyzer found \d+ problem\(s\)\.'
    }

    It 'fails when there is nothing to lint' {
        $result = Invoke-Lint ''

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match '::error::No PowerShell scripts under'
    }
}
