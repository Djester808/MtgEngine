BeforeAll {
    . "$PSScriptRoot/Invoke-CiScript.ps1"

    # Output of the real command on a two-project solution, paths shortened.
    $script:vulnerableReport = Get-Content -LiteralPath "$PSScriptRoot/fixtures/vulnerable-packages.json" -Raw

    # Stands in for the real command: a function wins over a program of the same name.
    # Its state is a table because $script: here means the script under test.
    $script:stub = @{}
    function dotnet {
        $command = $args[0]
        $stub.Calls += "$args"
        $exitCode = if ($command -eq $stub.FailingCommand) { 7 } else { 0 }
        Set-Variable -Name LASTEXITCODE -Scope Global -Value $exitCode
        switch ($command) {
            'restore' { 'Restore complete' }
            'list' { $stub.Report -split "`r?`n" }
            'sln' { 'Project(s)', '----------', 'Alpha\Alpha.csproj', 'Beta\Beta.csproj' }
        }
    }

    function Invoke-PackageCheck([string] $Report, [string] $FailingCommand = '', [string] $Solution = 'Fixture.sln') {
        $stub.Report = $Report
        $stub.FailingCommand = $FailingCommand
        $stub.Calls = @()
        Invoke-CiScript 'check-vulnerable-packages.ps1' @{ Solution = $Solution }
    }

    function Get-Report([string] $Projects, [int] $Version = 1, [string] $Problems = '[]') {
        "{ `"version`": $Version, `"problems`": $Problems, `"projects`": $Projects }"
    }

    $script:cleanProjects = '[{ "path": "C:/src/Alpha/Alpha.csproj" }, { "path": "C:/src/Beta/Beta.csproj" }]'
}

Describe 'check-vulnerable-packages.ps1' {
    It 'passes a report that covers every project and lists no package' {
        $result = Invoke-PackageCheck (Get-Report $cleanProjects)

        $result.ExitCode | Should -Be 0 -Because $result.Log
        $result.Summary | Should -Match 'No known vulnerabilities in any direct or transitive package\.'
    }

    It 'asks for transitive packages and restores without the audit' {
        $null = Invoke-PackageCheck (Get-Report $cleanProjects)

        # A function receives -p:X as two arguments; the real program receives one.
        $stub.Calls -match '^restore Fixture\.sln -p: ?NuGetAudit=false$' | Should -HaveCount 1
        $stub.Calls -match '^list Fixture\.sln package --vulnerable .*--include-transitive' | Should -HaveCount 1
    }

    It 'fails on a real vulnerable report and names the direct and the transitive package' {
        $result = Invoke-PackageCheck $vulnerableReport

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match '::error::2 vulnerable package reference\(s\) and 0 problem\(s\) found\.'
        $result.Summary | Should -Match ([regex]::Escape('| Alpha | net10.0 | NuGet.Packaging | 6.0.0 | True | Critical | https://github.com/advisories/GHSA-68w7-72jg-6qpp |'))
        $result.Summary | Should -Match ([regex]::Escape('| Alpha | net10.0 | NuGet.Common | 6.0.0 | False | High | https://github.com/advisories/GHSA-6qmf-mmc7-6c2p |'))
    }

    It 'fails on a listed package without an advisory' {
        $result = Invoke-PackageCheck (Get-Report @'
[{ "path": "Alpha.csproj", "frameworks": [{ "framework": "net10.0", "topLevelPackages": [{ "id": "Odd", "resolvedVersion": "1.0.0" }] }] },
 { "path": "Beta.csproj" }]
'@)

        $result.ExitCode | Should -Be 1
        $result.Summary | Should -Match ([regex]::Escape('| Alpha | net10.0 | Odd | 1.0.0 | True | (missing) | (missing) |'))
    }

    It 'fails on a problem the report names' {
        $result = Invoke-PackageCheck (Get-Report $cleanProjects -Problems '[{ "level": "error", "text": "No assets file was found" }]')

        $result.ExitCode | Should -Be 1
        $result.Summary | Should -Match '- error: No assets file was found'
        $result.Summary | Should -Not -Match 'No known vulnerabilities'
    }

    It 'fails when the report leaves out a project of the solution' {
        $result = Invoke-PackageCheck (Get-Report '[{ "path": "Alpha.csproj" }]')

        $result.ExitCode | Should -Be 1
        $result.Summary | Should -Match 'the report covers 1 project\(s\); the solution holds 2\.'
    }

    It 'expects one project when it is given a project file' {
        $result = Invoke-PackageCheck (Get-Report '[{ "path": "Alpha.csproj" }]') -Solution 'Alpha.csproj'

        $result.ExitCode | Should -Be 0 -Because $result.Log
    }

    It 'fails on <Case> instead of a report' -ForEach @(
        @{ Case = 'text'; Report = 'Something went wrong'; Reason = 'Conversion from JSON failed' }
        @{ Case = 'nothing'; Report = ''; Reason = '::error::dotnet list package printed no report\.' }
    ) {
        $result = Invoke-PackageCheck $Report

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match $Reason
        $result.Summary | Should -Not -Match 'No known vulnerabilities'
    }

    It 'fails on a report version it does not know' {
        $result = Invoke-PackageCheck (Get-Report $cleanProjects -Version 2)

        $result.ExitCode | Should -Be 1
        $result.Summary | Should -Match "unexpected report version '2'"
    }

    It 'fails when <Command> fails, even if the report is clean' -ForEach @(
        @{ Command = 'restore'; Message = 'dotnet restore failed with exit code 7' }
        @{ Command = 'list'; Message = 'dotnet list package failed with exit code 7' }
        @{ Command = 'sln'; Message = 'dotnet sln list failed with exit code 7' }
    ) {
        $result = Invoke-PackageCheck (Get-Report $cleanProjects) -FailingCommand $Command

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match "::error::$Message"
    }
}
