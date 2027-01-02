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

    The report must name every project the solution holds, or the check fails:
    an empty or reshaped report is not evidence of a clean graph.

    The list command does not honour NuGetAuditSuppress. A risk accepted in a
    project file still fails this check until the package is updated or this
    script learns the suppression.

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

function Get-ReportArray($Object, [string] $Name) {
    # The JSON report leaves a key out when it has nothing to say, and strict mode
    # throws on a missing property.
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property -or $null -eq $property.Value) { return @() }
    return @($property.Value)
}

function Get-Text($Object, [string] $Name) {
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property -or $null -eq $property.Value -or "$($property.Value)" -eq '') { return '(missing)' }
    return "$($property.Value)"
}

dotnet restore $Solution -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) {
    Write-Output "::error::dotnet restore failed with exit code $LASTEXITCODE; the package graph could not be checked."
    exit 1
}

$json = dotnet list $Solution package --vulnerable --include-transitive --no-restore --format json
if ($LASTEXITCODE -ne 0) {
    $json | Write-Output
    Write-Output "::error::dotnet list package failed with exit code $LASTEXITCODE."
    exit 1
}
$report = ($json -join "`n") | ConvertFrom-Json
if ($null -eq $report) {
    Write-Output '::error::dotnet list package printed no report.'
    exit 1
}

$problems = @(
    foreach ($problem in Get-ReportArray $report 'problems') {
        "$(Get-Text $problem 'level'): $(Get-Text $problem 'text')"
    }
)

$expectedProjects = 1
if ($Solution -match '\.slnx?$') {
    $listed = dotnet sln $Solution list
    if ($LASTEXITCODE -ne 0) {
        Write-Output "::error::dotnet sln list failed with exit code $LASTEXITCODE."
        exit 1
    }
    $expectedProjects = @($listed | Where-Object { $_ -match 'proj$' }).Count
}
$reportedProjects = @(Get-ReportArray $report 'projects').Count
if ((Get-Text $report 'version') -ne '1') {
    $problems += "error: unexpected report version '$(Get-Text $report 'version')'; this script reads version 1."
}
if ($reportedProjects -ne $expectedProjects) {
    $problems += "error: the report covers $reportedProjects project(s); the solution holds $expectedProjects."
}

$findings = @()
foreach ($project in Get-ReportArray $report 'projects') {
    foreach ($framework in Get-ReportArray $project 'frameworks') {
        foreach ($kind in 'topLevelPackages', 'transitivePackages') {
            foreach ($package in Get-ReportArray $framework $kind) {
                # The report lists only vulnerable packages, so a listed package with
                # no readable advisory is still a finding.
                $vulnerabilities = @(Get-ReportArray $package 'vulnerabilities')
                if ($vulnerabilities.Count -eq 0) { $vulnerabilities = @([pscustomobject]@{}) }
                foreach ($vulnerability in $vulnerabilities) {
                    $findings += [pscustomobject]@{
                        Project   = [IO.Path]::GetFileNameWithoutExtension((Get-Text $project 'path'))
                        Framework = Get-Text $framework 'framework'
                        Package   = Get-Text $package 'id'
                        Version   = Get-Text $package 'resolvedVersion'
                        Direct    = $kind -eq 'topLevelPackages'
                        Severity  = Get-Text $vulnerability 'severity'
                        Advisory  = Get-Text $vulnerability 'advisoryurl'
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
    foreach ($problem in $problems) { $lines += "- $problem" }
}

$lines | Write-Output
if ($env:GITHUB_STEP_SUMMARY) {
    $lines | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}

if ($findings.Count -gt 0 -or $problems.Count -gt 0) {
    Write-Output "::error::$($findings.Count) vulnerable package reference(s) and $($problems.Count) problem(s) found."
    exit 1
}
