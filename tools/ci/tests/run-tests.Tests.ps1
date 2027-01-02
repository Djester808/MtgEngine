BeforeAll {
    function Invoke-Runner([hashtable] $Files) {
        # A process of its own: Pester cannot run inside a running test.
        $folder = Join-Path $TestDrive ([guid]::NewGuid())
        $null = [IO.Directory]::CreateDirectory($folder)
        foreach ($name in $Files.Keys) { Set-Content -LiteralPath "$folder/$name.Tests.ps1" -Value $Files[$name] }
        $log = pwsh -NoProfile -File "$PSScriptRoot/run-tests.ps1" -Path $folder
        [pscustomobject]@{ ExitCode = $LASTEXITCODE; Log = $log -join "`n" }
    }

    $script:good = "Describe 'a' { It 'passes' { 1 | Should -Be 1 } }"
}

Describe 'run-tests.ps1' {
    It 'passes when every test passes' {
        $result = Invoke-Runner @{ good = $good }

        $result.ExitCode | Should -Be 0 -Because $result.Log
    }

    It 'fails on <Case>' -ForEach @(
        @{ Case = 'a failed test'; Code = "Describe 'b' { It 'fails' { 1 | Should -Be 2 } }"; Count = '1 of 2' }
        @{ Case = 'a skipped test'; Code = "Describe 'b' { It 'waits' -Skip { } }"; Count = '1 of 2' }
        @{ Case = 'a file that does not load'; Code = "throw 'broken'"; Count = '1 of 1' }
    ) {
        $result = Invoke-Runner @{ good = $good; other = $Code }

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match "::error::CI script tests: $Count passed\."
    }

    It 'fails when a folder holds no test' {
        $result = Invoke-Runner @{ empty = '' }

        $result.ExitCode | Should -Be 1
        $result.Log | Should -Match '::error::CI script tests: 0 of 0 passed\.'
    }
}
