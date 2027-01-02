BeforeAll {
    . "$PSScriptRoot/Invoke-CiScript.ps1"

    function Add-FakeModule([string] $Version) {
        $folder = "$TestDrive/modules/CiFake/$Version"
        $null = [IO.Directory]::CreateDirectory($folder)
        New-ModuleManifest -Path "$folder/CiFake.psd1" -ModuleVersion $Version
    }
}

Describe 'import-module.ps1' {
    BeforeEach {
        $script:previousModulePath = $env:PSModulePath
        $env:PSModulePath = "$TestDrive/modules$([IO.Path]::PathSeparator)$env:PSModulePath"
        # Stands in for the download from PowerShell Gallery.
        Mock Install-PSResource { Add-FakeModule '1.0.0' }
    }

    AfterEach {
        $env:PSModulePath = $previousModulePath
        Remove-Module CiFake -ErrorAction Ignore
        Remove-Item -LiteralPath "$TestDrive/modules" -Recurse
    }

    It 'installs and imports the pinned version when only a newer one is there' {
        Add-FakeModule '2.0.0'

        $result = Invoke-CiScript 'import-module.ps1' @{ Name = 'CiFake'; Version = '1.0.0' }

        $result.ExitCode | Should -Be 0 -Because $result.Log
        Should -Invoke Install-PSResource -Times 1 -Exactly -ParameterFilter {
            "$Name" -eq 'CiFake' -and $Version -eq '[1.0.0]' -and "$Repository" -eq 'PSGallery'
        }
        (Get-Module CiFake).Version | Should -Be '1.0.0'
    }

    It 'installs nothing when the pinned version is there' {
        Add-FakeModule '1.0.0'

        $result = Invoke-CiScript 'import-module.ps1' @{ Name = 'CiFake'; Version = '1.0.0' }

        $result.ExitCode | Should -Be 0 -Because $result.Log
        Should -Invoke Install-PSResource -Times 0 -Exactly
        (Get-Module CiFake).Version | Should -Be '1.0.0'
    }
}
