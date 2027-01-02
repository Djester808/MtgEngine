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
        $result.Log | Should -Match 'found no problems in 1 file\(s\)'
    }

    It 'fails on <Severity>' -ForEach @(
        @{ Severity = 'a Warning'; Code = "Write-Host 'seen by nobody'"; Finding = 'Warning PSAvoidUsingWriteHost' }
        @{ Severity = 'an Error'; Code = "Get-Date -ComputerName 'fixed-name'"; Finding = 'Error PSAvoidUsingComputerNameHardcoded' }
        @{ Severity = 'a script that does not parse'; Code = 'if ('; Finding = 'ParseError' }
    ) {
        $result = Invoke-Lint $Code

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match "sample\.ps1:1 $Finding"
        $result.Log | Should -Match '::error::The PowerShell lint found \d+ problem\(s\)\.'
    }

    It 'fails when there is nothing to lint' {
        $result = Invoke-Lint ''

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match '::error::No PowerShell files to lint\.'
    }

    It 'fails on a suppression <Case>' -ForEach @(
        @{ Case = 'without a reason'; Reason = '' }
        @{ Case = 'with an empty reason'; Reason = ", Justification = ' '" }
    ) {
        $result = Invoke-Lint "[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', ''$Reason)]`nparam()`nWrite-Output 'fine'"

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match 'sample\.ps1:1 suppresses a rule without a Justification\.'
    }

    It 'lists a suppression that has a reason' {
        $result = Invoke-Lint "[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'colour for a person')]`nparam()`nWrite-Host 'seen'"

        $result.ExitCode | Should -Be 0 -Because $result.Log
        $result.Log | Should -Match "sample\.ps1:1 suppresses 'PSAvoidUsingWriteHost': colour for a person"
    }

    It 'lints the scripts outside tools/ci when it gets no path' {
        $result = Invoke-CiScript 'lint-scripts.ps1' @{}

        $result.Log | Should -Match 'Linting .*[\\/]tests[\\/]smoke\.ps1'
        $result.Log | Should -Match 'Linting .*[\\/]Inspect-CardMetadata\.ps1'
        $result.Log | Should -Match 'Linting .*[\\/]tools[\\/]ci[\\/]lint-scripts\.ps1'
    }
}
