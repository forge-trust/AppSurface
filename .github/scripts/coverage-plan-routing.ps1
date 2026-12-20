<#
.SYNOPSIS
Publishes or verifies the six solution coverage routing decisions.
.DESCRIPTION
Publish writes the validated decisions to GITHUB_OUTPUT and returns the selection
for inventory planning. Verify compares a fresh selection to the published job
outputs supplied in the receiving step's environment.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Publish', 'Verify')]
    [string]$Mode,

    [Parameter(Mandatory)]
    [string]$SelectionPath
)

$ErrorActionPreference = 'Stop'

$routes = [ordered]@{
    requiresCoverage = @{ Output = 'requires_coverage'; Environment = 'COVERAGE_REQUIRED'; Label = 'solution coverage' }
    requiresSolutionCoverage = @{ Output = 'requires_solution_coverage'; Environment = 'COVERAGE_SOLUTION_REQUIRED'; Label = 'repository-wide solution coverage' }
    requiresScopedCoverage = @{ Output = 'requires_scoped_coverage'; Environment = 'COVERAGE_SCOPED_REQUIRED'; Label = 'scoped coverage' }
    requiresNativeCoverage = @{ Output = 'requires_native_coverage'; Environment = 'COVERAGE_NATIVE_REQUIRED'; Label = 'native coverage' }
    useV3FanIn = @{ Output = 'use_v3_fanin'; Environment = 'COVERAGE_USE_V3_FANIN'; Label = 'v3 fan-in' }
    includeKeycloakNativeCoverage = @{ Output = 'include_keycloak_native_coverage'; Environment = 'COVERAGE_INCLUDE_KEYCLOAK'; Label = 'Keycloak native coverage' }
}

$selection = Get-Content -LiteralPath $SelectionPath -Raw | ConvertFrom-Json -AsHashtable -NoEnumerate
if ($selection -isnot [System.Collections.IDictionary]) {
    throw 'Coverage selection must be a JSON object.'
}

$decisions = @{}
foreach ($field in $routes.Keys) {
    $value = $selection[$field]
    if ($value -isnot [bool]) {
        throw "Coverage selection requires a boolean '$field' decision."
    }
    $decisions[$field] = $value.ToString().ToLowerInvariant()
}

if ($Mode -eq 'Publish') {
    $outputLines = foreach ($field in $routes.Keys) {
        "$($routes[$field].Output)=$($decisions[$field])"
    }
    $outputLines | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8NoBOM
    return $selection
}

foreach ($field in $routes.Keys) {
    $route = $routes[$field]
    $published = [Environment]::GetEnvironmentVariable($route.Environment)
    if ($decisions[$field] -cne $published) {
        [Console]::Error.WriteLine("The $($route.Label) decision does not match the coverage plan for this checkout.")
        exit 1
    }
}
