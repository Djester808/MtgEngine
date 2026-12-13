<#
.SYNOPSIS
    Fails when any project in the solution resolves a NuGet package with a known
    vulnerability, direct or transitive.

.DESCRIPTION
    `dotnet list package --vulnerable` exits 0 even when it finds vulnerable
    packages, so its exit code cannot gate CI. This script reads its JSON report
    instead and fails on any vulnerability, and on any problem the command
    reports (fail closed: an unreadable report is a failure, not a pass).

    It restores with the NuGet audit switched off first. With TreatWarningsAsErrors
    on, the audit turns a vulnerable graph into a restore error, and the list
    command can then report nothing but "Restore failed". Restoring without the
    audit lets the report name the package, version and advisory. The strict
    restore that runs after this script audits again, so the two gates back each
    other up.

    Run it locally from the repository root:
        powershell -File tools/ci/check-vulnerable-packages.ps1 -Solution MtgEngine.sln

.PARAMETER Solution
    The solution or project file to check.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $Solution
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-Items($Object, [string] $Name) {
    # The JSON report leaves a key out when it has nothing to say, and strict mode
    # throws on a missing property.
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property -or $null -eq $property.Value) { return @() }
    return @($property.Value)
}

dotnet restore $Solution -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) {
    Write-Host "::error::dotnet restore failed with exit code $LASTEXITCODE; the package graph could not be checked."
    exit 1
}

$json = dotnet list $Solution package --vulnerable --include-transitive --no-restore --format json
if ($LASTEXITCODE -ne 0) {
    $json | ForEach-Object { Write-Host $_ }
    Write-Host "::error::dotnet list package failed with exit code $LASTEXITCODE."
    exit 1
}
$report = ($json -join "`n") | ConvertFrom-Json

$problems = @(Get-Items $report 'problems')
foreach ($problem in $problems) {
    Write-Host "Problem ($($problem.level)): $($problem.text)"
}

$findings = @()
foreach ($project in Get-Items $report 'projects') {
    foreach ($framework in Get-Items $project 'frameworks') {
        foreach ($kind in 'topLevelPackages', 'transitivePackages') {
            foreach ($package in Get-Items $framework $kind) {
                foreach ($vulnerability in Get-Items $package 'vulnerabilities') {
                    $findings += [pscustomobject]@{
                        Project   = [IO.Path]::GetFileNameWithoutExtension($project.path)
                        Framework = $framework.framework
                        Package   = $package.id
                        Version   = $package.resolvedVersion
                        Direct    = $kind -eq 'topLevelPackages'
                        Severity  = $vulnerability.severity
                        Advisory  = $vulnerability.advisoryurl
                    }
                }
            }
        }
    }
}

$lines = @('## Vulnerable packages', '')
if ($findings.Count -eq 0 -and $problems.Count -eq 0) {
    $lines += 'No known vulnerabilities in any direct or transitive package.'
}
if ($findings.Count -gt 0) {
    $lines += '| Project | Framework | Package | Version | Direct | Severity | Advisory |'
    $lines += '|---|---|---|---|---|---|---|'
    foreach ($f in $findings) {
        $lines += "| $($f.Project) | $($f.Framework) | $($f.Package) | $($f.Version) | $($f.Direct) | $($f.Severity) | $($f.Advisory) |"
    }
}
if ($problems.Count -gt 0) {
    $lines += ''
    $lines += 'The check reported problems, so the package graph was not fully checked:'
    foreach ($problem in $problems) { $lines += "- $($problem.level): $($problem.text)" }
}

$lines | ForEach-Object { Write-Host $_ }
if ($env:GITHUB_STEP_SUMMARY) {
    $lines | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}

if ($findings.Count -gt 0 -or $problems.Count -gt 0) {
    Write-Host "::error::$($findings.Count) vulnerable package reference(s) and $($problems.Count) problem(s) found."
    exit 1
}
