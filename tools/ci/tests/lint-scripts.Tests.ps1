BeforeAll {
    . "$PSScriptRoot/Invoke-CiScript.ps1"

    function Invoke-Lint([string] $Code, [string] $Name = 'sample.ps1') {
        # Linted in a subfolder, so the gate must recurse to see it.
        $folder = Join-Path $TestDrive ([guid]::NewGuid())
        $null = [IO.Directory]::CreateDirectory("$folder/nested")
        if ($Code) { Set-Content -LiteralPath "$folder/nested/$Name" -Value $Code }
        Invoke-CiScript 'lint-scripts.ps1' @{ Path = $folder }
    }

    function Invoke-RepositoryLint([string] $TrackedFile) {
        # The gate without a path, in a repository of its own. No tracked file: no repository.
        $repository = Join-Path $TestDrive ([guid]::NewGuid())
        $null = [IO.Directory]::CreateDirectory("$repository/tools/ci")
        foreach ($file in 'lint-scripts.ps1', 'import-module.ps1', 'PSScriptAnalyzerSettings.psd1') {
            Copy-Item -LiteralPath "$PSScriptRoot/../$file" -Destination "$repository/tools/ci"
        }
        if ($TrackedFile) {
            Set-Content -LiteralPath "$repository/$TrackedFile" -Value "Write-Host 'seen'"
            $null = git -C $repository init --quiet
            $null = git -C $repository add --all
        }
        Invoke-CiScript 'lint-scripts.ps1' @{} -Folder "$repository/tools/ci"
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
        @{ Case = 'whose reason is $null'; Reason = ', Justification = $null' }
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

    It 'lints a <Kind> file too' -ForEach @(
        @{ Kind = '.psm1'; Code = "Write-Host 'seen'" }
        @{ Kind = '.psd1'; Code = '@{ Broken = ' }
    ) {
        $result = Invoke-Lint $Code "sample$Kind"

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match "sample\${Kind}:1 (Warning|ParseError) "
    }

    It 'sees a finding in a tracked file whose name has <Case>' -ForEach @(
        @{ Case = 'a letter outside ASCII'; Name = "m$([char] 0xFC)nze.ps1" }
        @{ Case = 'brackets'; Name = 'a[1].ps1' }
    ) {
        $result = Invoke-RepositoryLint $Name

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match "$([regex]::Escape($Name)):1 Warning PSAvoidUsingWriteHost"
    }

    It 'fails when git cannot list the files' {
        $result = Invoke-RepositoryLint ''

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match '::error::git ls-files failed with exit code 128\.'
    }

    It 'lints the scripts outside tools/ci when it gets no path' {
        $result = Invoke-CiScript 'lint-scripts.ps1' @{}

        $result.Log | Should -Match 'Linting .*[\\/]tests[\\/]smoke\.ps1'
        $result.Log | Should -Match 'Linting .*[\\/]Inspect-CardMetadata\.ps1'
        $result.Log | Should -Match 'Linting .*[\\/]tools[\\/]ci[\\/]lint-scripts\.ps1'
    }
}
