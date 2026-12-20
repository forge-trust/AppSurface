<#
.SYNOPSIS
Translates the planned native coverage route into dogfood adapter arguments.
.DESCRIPTION
Both native attestation steps supply the same planning outputs. This function
validates their version and diff selection before either step runs the adapter.
#>

function Resolve-NativeCoverageRoute {
    $contractVersion = switch -CaseSensitive ($env:COVERAGE_USE_V3_FANIN) {
        'true' { '3' }
        'false' { '2' }
        default { throw 'Coverage planning did not publish a valid v3 fan-in decision.' }
    }
    $diffBase = $env:COVERAGE_DIFF_BASE
    $adapterArguments = @('--contract-version', $contractVersion)
    if ($contractVersion -eq '3') {
        if ($diffBase -cnotmatch '^[0-9a-f]{40}$') {
            throw 'Native v3 coverage requires the full immutable pull-request base SHA-1 commit ID.'
        }
        if ([string]::IsNullOrWhiteSpace($env:COVERAGE_V3_DIFF_POLICY_ID)) {
            throw 'Coverage planning did not publish a v3 diff policy.'
        }
        $adapterArguments += @('--diff-policy-id', $env:COVERAGE_V3_DIFF_POLICY_ID)
    }
    if ($diffBase) { $adapterArguments += @('--diff-base', $diffBase) }
    if ($env:COVERAGE_INCLUDE_KEYCLOAK -ceq 'true') {
        if ($contractVersion -ne '3') { throw 'The Keycloak native inventory requires contract version 3.' }
        $adapterArguments += @('--include-keycloak-native', 'true')
    }
    return @{
        ContractVersion = $contractVersion
        Arguments = $adapterArguments
    }
}

function New-NativeCoverageCommand {
    param(
        [string]$Repository,
        [string]$Platform,
        [string[]]$CollectionArguments
    )

    $route = Resolve-NativeCoverageRoute
    $adapter = @('--operation', 'native', '--repository', $Repository, '--cli', $env:COVERAGE_CLI_PATH,
        '--output', $env:COVERAGE_DOGFOOD_OUTPUT, '--configuration', 'Release', '--native-platform', $Platform,
        '--run-scope', $env:GITHUB_REPOSITORY, '--run-id', $env:GITHUB_RUN_ID, '--attempt', $env:COVERAGE_RUN_ATTEMPT)
    $command = @('run', '--project', 'tools/ForgeTrust.AppSurface.Coverage.Dogfood/ForgeTrust.AppSurface.Coverage.Dogfood.csproj',
        '--configuration', 'Release', '--no-restore', '--') + $adapter + $route.Arguments + $CollectionArguments

    return @{
        RouteContractVersion = $route.ContractVersion
        Command = $command
    }
}
