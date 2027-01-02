<#
.SYNOPSIS
    Imports one exact version of a PowerShell module, installing it first when it
    is missing.

.DESCRIPTION
    The runner image carries Pester and PSScriptAnalyzer and moves them forward
    without notice. A pinned version keeps a new rule or a new major version from
    failing an unrelated pull request. The pinned versions are the ones on the
    image, so the install runs only after the image moves on, or on a developer's
    machine (for the current user only).

.PARAMETER Name
    The module to import.

.PARAMETER Version
    The exact version to import.
#>
#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $Name,

    [Parameter(Mandatory = $true)]
    [version] $Version
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$pinned = @{ ModuleName = $Name; RequiredVersion = $Version }
if (-not (Get-Module -ListAvailable -FullyQualifiedName $pinned)) {
    Install-PSResource -Name $Name -Version "[$Version]" -Repository PSGallery -Scope CurrentUser -TrustRepository
}
Import-Module -FullyQualifiedName $pinned -Global
