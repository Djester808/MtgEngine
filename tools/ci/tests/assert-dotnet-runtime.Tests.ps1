BeforeAll {
    . "$PSScriptRoot/Invoke-CiScript.ps1"

    # Stands in for the real command: a function wins over a program of the same name.
    # Its state is a table because $script: here means the script under test.
    $script:stub = @{}
    function dotnet {
        Set-Variable -Name LASTEXITCODE -Scope Global -Value $stub.ExitCode
        $stub.Runtimes
    }

    function Invoke-RuntimeCheck([string[]] $Runtimes, [int] $DotnetExitCode = 0) {
        $stub.Runtimes = $Runtimes | ForEach-Object { "$_ [C:\Program Files\dotnet\shared]" }
        $stub.ExitCode = $DotnetExitCode
        Invoke-CiScript 'assert-dotnet-runtime.ps1' @{ Minimum = '10.0.16' }
    }
}

Describe 'assert-dotnet-runtime.ps1' {
    It 'passes when both frameworks are <Case> the floor' -ForEach @(
        @{ Case = 'at'; Version = '10.0.16' }
        @{ Case = 'above'; Version = '10.0.100' }
    ) {
        $result = Invoke-RuntimeCheck "Microsoft.NETCore.App $Version", "Microsoft.AspNetCore.App $Version"

        $result.ExitCode | Should -Be 0 -Because $result.Log
        $result.Log | Should -Match ([regex]::Escape("Microsoft.NETCore.App $Version meets the required 10.0.16."))
        $result.Log | Should -Match ([regex]::Escape("Microsoft.AspNetCore.App $Version meets the required 10.0.16."))
    }

    It 'fails when only <Framework> is one patch below the floor' -ForEach @(
        @{ Framework = 'Microsoft.NETCore.App'; Other = 'Microsoft.AspNetCore.App' }
        @{ Framework = 'Microsoft.AspNetCore.App'; Other = 'Microsoft.NETCore.App' }
    ) {
        $result = Invoke-RuntimeCheck "$Framework 10.0.15", "$Other 10.0.16"

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match ([regex]::Escape("$Framework 10.0.15 is below the required 10.0.16."))
        $result.Log | Should -Match '::error::'
    }

    It 'judges the newest patch, whatever order the runtimes are listed in' {
        $result = Invoke-RuntimeCheck @(
            'Microsoft.NETCore.App 10.0.16', 'Microsoft.NETCore.App 10.0.9'
            'Microsoft.AspNetCore.App 10.0.9', 'Microsoft.AspNetCore.App 10.0.16'
        )

        $result.ExitCode | Should -Be 0 -Because $result.Log
    }

    It 'does not accept <Case> in place of a patched runtime' -ForEach @(
        @{ Case = 'another major version'; Version = '11.0.0' }
        @{ Case = 'a preview'; Version = '10.0.20-preview.1.25080.5' }
    ) {
        $result = Invoke-RuntimeCheck "Microsoft.NETCore.App $Version", 'Microsoft.AspNetCore.App 10.0.16'

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match ([regex]::Escape('Microsoft.NETCore.App 10.x is not installed.'))
    }

    It 'fails when dotnet fails, even if it listed a patched runtime' {
        $result = Invoke-RuntimeCheck 'Microsoft.NETCore.App 10.0.16', 'Microsoft.AspNetCore.App 10.0.16' -DotnetExitCode 3

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match '::error::dotnet --list-runtimes failed with exit code 3\.'
    }
}
