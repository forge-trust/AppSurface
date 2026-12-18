# Run with pwsh -NoProfile -File tests/coverage-native-failure/contracts.ps1.
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot '../../.github/scripts/write-keycloak-native-failure-summary.ps1'
$scratch = [IO.Directory]::CreateTempSubdirectory('native-failure-contract-').FullName
$project = 'Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests.csproj'
$coreProject = 'Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/ForgeTrust.AppSurface.Auth.Keycloak.Tests.csproj'
$adapterNamespace = 'Fixture.Keycloak.Adapter.Tests'
$coreNamespace = 'ForgeTrust.AppSurface.Auth.Keycloak.Tests'
$inventory = @{
    projectExecutionStatuses = @('pending', 'running', 'completed', 'terminated', 'skipped-after-terminal')
    terminatedProjectExecutionStatus = 'terminated'
    producers = @(
        @{ id = 'darwin'; keycloak = $false; testProjects = @($project) }
        @{ id = 'darwin-arm64-keycloak'; keycloak = $true; testProjects = @($project, $coreProject) }
        @{ id = 'linux-arm64-keycloak'; keycloak = $true; testProjects = @($project) }
    )
    keycloakFailureSummaryNamespaces = @{
        $project = @($adapterNamespace)
        $coreProject = @($coreNamespace, "$coreNamespace.Tests")
    }
}
$inventoryJson = $inventory | ConvertTo-Json -Compress -Depth 5
$timings = Join-Path $scratch 'timings.json'
$report = Join-Path $scratch 'summary.json'

function Assert-Summary($producer, $status, $exitCode, [string[]]$failedMethods = @(), $expectedProject = $project) {
    & $script -CollectionDirectory $scratch -ProducerId $producer -InventoryJson $inventoryJson -OutputPath $report
    $actual = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json -AsHashtable
    if ($actual.Count -ne 6 -or $actual.schemaVersion -ne 2 -or $actual.producerId -cne $producer -or
        $actual.project -cne $expectedProject -or $actual.executionStatus -cne $status -or $actual.exitCode -ne $exitCode -or
        $actual.failedTestMethods -isnot [array] -or ($actual.failedTestMethods -join ',') -cne ($failedMethods -join ',')) {
        throw 'Unexpected Keycloak collection failure summary.'
    }
}

function Assert-InventoryRejected($producer, $candidateInventory, $expectedReason) {
    $invalidReport = Join-Path $scratch 'rejected-inventory.json'
    $candidateJson = $candidateInventory | ConvertTo-Json -Compress -Depth 5
    try {
        & $script -CollectionDirectory $scratch -ProducerId $producer -InventoryJson $candidateJson -OutputPath $invalidReport
    } catch {
        if (!$_.Exception.Message.Contains($expectedReason) -or (Test-Path -LiteralPath $invalidReport)) { throw }
        return
    }
    throw 'The failure summary accepted an invalid producer declaration.'
}

try {
    $failed = @{
        project = $project
        executionStatus = 'completed'
        exitCode = 17
        log = '/private/arbitrary-child-output.log'
        coverageArtifactCause = 'arbitrary child message'
    }
    $other = @{ project = 'other.csproj'; executionStatus = 'completed'; exitCode = 42 }
    @{ projects = @($other, $failed); diagnostics = 'arbitrary payload' } | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath $timings
    foreach ($producer in @('darwin-arm64-keycloak', 'linux-arm64-keycloak')) {
        Assert-Summary $producer 'completed' 17
    }

    foreach ($status in @('pending', 'running', 'skipped-after-terminal')) {
        @{ projects = @(@{ project = $project; executionStatus = $status; exitCode = $null }) } |
            ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $timings
        Assert-Summary 'linux-arm64-keycloak' $status $null
    }

    $junit = 'junit-coverage-1-ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests-0123abcd.xml'
    $junitPath = Join-Path $scratch $junit
    $testClass = "$adapterNamespace.AppSurfaceKeycloakSupervisedWorkflowTests"
    $result = @{ format = 'junit'; path = $junit; parserStatus = 'available' }
    $failed.testResults = @($result)
    $testCases = @"
<testsuites><testsuite>
  <testcase classname="$testClass" name="RunAsync(seedValue: hidden)"><failure message="private detail" /></testcase>
  <testcase classname="$testClass" name="RunAsync(another value)"><error>private detail</error></testcase>
  <testcase classname="$testClass" name="RejectsInvalidInput"><failure /></testcase>
  <testcase classname="$testClass" name="Passing" />
  <testcase classname="$testClass" name="custom display name"><failure /></testcase>
  <testcase classname="$coreNamespace.CoreTests" name="OtherProject"><failure /></testcase>
  <testcase classname="arbitrary.class" name="Other"><failure /></testcase>
</testsuite></testsuites>
"@
    Set-Content -LiteralPath $junitPath -Value $testCases
    @{ projects = @($failed) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
    Assert-Summary 'darwin-arm64-keycloak' 'completed' 17 @("$testClass.RunAsync", "$testClass.RejectsInvalidInput")

    $alternateJunit = 'managed-junit.result.xml'
    $alternatePath = Join-Path $scratch $alternateJunit
    Set-Content -LiteralPath $alternatePath -Value $testCases
    $failed.testResults = @(@{ format = 'junit'; path = $alternateJunit; parserStatus = 'parsed' })
    @{ projects = @($failed) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
    foreach ($producer in @('darwin-arm64-keycloak', 'linux-arm64-keycloak')) {
        Assert-Summary $producer 'completed' 17 @("$testClass.RunAsync", "$testClass.RejectsInvalidInput")
    }

    $failed.testResults += $result
    @{ projects = @($failed) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
    Assert-Summary 'darwin-arm64-keycloak' 'completed' 17
    $failed.testResults = @($result)
    @{ projects = @($failed) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings

    $manyCases = (1..25 | ForEach-Object {
        "<testcase classname=`"$testClass`" name=`"Case$_`"><failure /></testcase>"
    }) -join ''
    Set-Content -LiteralPath $junitPath -Value "<testsuite>$manyCases</testsuite>"
    $firstTwenty = 1..20 | ForEach-Object { "$testClass.Case$_" }
    Assert-Summary 'darwin-arm64-keycloak' 'completed' 17 $firstTwenty

    $nested = Join-Path $scratch 'nested'
    [void][IO.Directory]::CreateDirectory($nested)
    Copy-Item -LiteralPath $junitPath -Destination (Join-Path $nested $junit)
    foreach ($unsafePath in @("./$junit", "nested/$junit", "nested\$junit", "nested/../$junit", $junitPath)) {
        $result.path = $unsafePath
        @{ projects = @($failed) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
        Assert-Summary 'darwin-arm64-keycloak' 'completed' 17
    }
    if (!$IsWindows) {
        $result.path = 'linked-junit.xml'
        [void][IO.File]::CreateSymbolicLink((Join-Path $scratch $result.path), $alternatePath)
        @{ projects = @($failed) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
        Assert-Summary 'darwin-arm64-keycloak' 'completed' 17
    }
    $result.path = $junit
    @{ projects = @($failed) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
    Set-Content -LiteralPath $junitPath -Value "<!DOCTYPE testsuite [<!ENTITY ignored 'data'>]><testsuite>$manyCases</testsuite>"
    Assert-Summary 'darwin-arm64-keycloak' 'completed' 17

    @{ projects = @($other) } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $timings
    Assert-Summary 'linux-arm64-keycloak' 'unavailable' $null

    $failed.executionStatus = 'arbitrary payload'
    $failed.exitCode = '17'
    @{ projects = @($failed) } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $timings
    Assert-Summary 'linux-arm64-keycloak' 'unavailable' $null

    'not JSON' | Set-Content -LiteralPath $timings
    Assert-Summary 'linux-arm64-keycloak' 'unavailable' $null

    (' ' * 1MB) | Set-Content -LiteralPath $timings
    Assert-Summary 'linux-arm64-keycloak' 'unavailable' $null

    Remove-Item -LiteralPath $timings
    Assert-Summary 'darwin-arm64-keycloak' 'unavailable' $null

    $coreClass = "$coreNamespace.Tests.InfrastructureTests"
    $coreMethod = "$coreClass.ReadsCoreConfiguration"
    $rootCoreClass = "$coreNamespace.ConfigurationTests"
    $rootCoreMethod = "$rootCoreClass.RejectsInvalidConfiguration"
    $coreJunit = 'junit-coverage-1-ForgeTrust.AppSurface.Auth.Keycloak.Tests-89abcdef.xml'
    Set-Content -LiteralPath (Join-Path $scratch $coreJunit) -Value @"
<testsuite>
  <testcase classname="$coreClass" name="ReadsCoreConfiguration(seedValue: hidden)"><failure message="private detail" /></testcase>
  <testcase classname="$rootCoreClass" name="RejectsInvalidConfiguration"><failure /></testcase>
  <testcase classname="$testClass" name="OtherProject"><failure /></testcase>
  <testcase classname="arbitrary.class" name="Ignored"><failure /></testcase>
</testsuite>
"@
    $adapterEntry = @{ project = $project; executionStatus = 'completed'; exitCode = 0 }
    $coreEntry = @{
        project = $coreProject
        executionStatus = 'completed'
        exitCode = 17
        testResults = @(@{ format = 'junit'; path = $coreJunit; parserStatus = 'available' })
    }
    @{ projects = @($adapterEntry, $coreEntry) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
    Assert-Summary 'darwin-arm64-keycloak' 'completed' 17 @($coreMethod, $rootCoreMethod) -expectedProject $coreProject
    Assert-Summary 'linux-arm64-keycloak' 'completed' 0

    $terminatedAdapterEntry = @{ project = $project; executionStatus = 'terminated'; exitCode = $null; testResults = @() }
    @{ projects = @($terminatedAdapterEntry, $coreEntry) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
    Assert-Summary 'darwin-arm64-keycloak' 'completed' 17 @($coreMethod, $rootCoreMethod) -expectedProject $coreProject

    $adapterEntry.exitCode = 19
    @{ projects = @($coreEntry, $adapterEntry) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
    Assert-Summary 'darwin-arm64-keycloak' 'completed' 19

    $adapterEntry.exitCode = 0
    $coreEntry.exitCode = 0
    @{ projects = @($adapterEntry, $coreEntry) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
    Assert-Summary 'darwin-arm64-keycloak' 'completed' 0

    $terminatedCoreEntry = @{ project = $coreProject; executionStatus = 'terminated'; exitCode = $null; testResults = @() }
    @{ projects = @($adapterEntry, $terminatedCoreEntry) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
    Assert-Summary 'darwin-arm64-keycloak' 'terminated' $null -expectedProject $coreProject
    Assert-Summary 'linux-arm64-keycloak' 'completed' 0

    foreach ($invalidExitCode in @([long]2147483648, [long]-2147483649)) {
        $adapterEntry.exitCode = $invalidExitCode
        @{ projects = @($adapterEntry, $coreEntry) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
        Assert-Summary 'darwin-arm64-keycloak' 'completed' $null
    }
    $adapterEntry.Remove('exitCode')
    @{ projects = @($adapterEntry, $coreEntry) } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $timings
    Assert-Summary 'darwin-arm64-keycloak' 'completed' $null

    $producerError = 'must identify exactly one Keycloak producer'
    Assert-InventoryRejected 'unknown-producer' $inventory $producerError
    Assert-InventoryRejected 'darwin' $inventory $producerError
    $duplicate = $inventory.producers[1]
    Assert-InventoryRejected 'darwin-arm64-keycloak' @{ producers = @($duplicate, $duplicate) } $producerError
    Assert-InventoryRejected 'darwin-arm64-keycloak' @{
        producers = @(@{ id = 'darwin-arm64-keycloak'; keycloak = $true; testProjects = @() })
    } 'must declare one or two test projects'
    Assert-InventoryRejected 'darwin-arm64-keycloak' @{
        producers = @(@{ id = 'darwin-arm64-keycloak'; keycloak = $true; testProjects = @('Auth/../other.csproj') })
    } 'must declare repository-relative test project paths under Auth'
    Assert-InventoryRejected 'darwin-arm64-keycloak' @{
        producers = $inventory.producers
        keycloakFailureSummaryNamespaces = @{ $project = @($adapterNamespace) }
    } 'must declare failure-summary namespaces'
    Assert-InventoryRejected 'linux-arm64-keycloak' @{
        producers = $inventory.producers
        keycloakFailureSummaryNamespaces = @{ $project = @('Fixture.*') }
    } 'has an invalid failure-summary namespace'

    $statusError = 'invalid execution status declaration'
    foreach ($invalidCase in @(
        @{ statuses = $null }
        @{ statuses = 'completed' }
        @{ statuses = @() }
        @{ statuses = @('completed', 'completed') }
        @{ statuses = @('Completed') }
        @{ statuses = @('bad status') }
        @{ statuses = @(42) }
    )) {
        $invalidInventory = $inventoryJson | ConvertFrom-Json -AsHashtable
        $invalidInventory.projectExecutionStatuses = $invalidCase.statuses
        Assert-InventoryRejected 'linux-arm64-keycloak' $invalidInventory $statusError
    }
    $invalidInventory = $inventoryJson | ConvertFrom-Json -AsHashtable
    $invalidInventory.terminatedProjectExecutionStatus = 'unknown'
    Assert-InventoryRejected 'linux-arm64-keycloak' $invalidInventory $statusError

    # A changed trusted inventory governs both the allowlist and terminated selection.
    $alternateInventory = $inventoryJson | ConvertFrom-Json -AsHashtable
    $alternateInventory.projectExecutionStatuses = @('pending', 'running', 'completed', 'aborted', 'skipped-after-terminal', 'extra')
    $alternateInventory.terminatedProjectExecutionStatus = 'aborted'
    $inventoryJson = $alternateInventory | ConvertTo-Json -Compress -Depth 5
    @{ projects = @(
        @{ project = $project; executionStatus = 'completed'; exitCode = 0 }
        @{ project = $coreProject; executionStatus = 'aborted'; exitCode = $null }
    ) } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $timings
    Assert-Summary 'darwin-arm64-keycloak' 'aborted' $null -expectedProject $coreProject
    @{ projects = @(@{ project = $project; executionStatus = 'extra'; exitCode = $null }) } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $timings
    Assert-Summary 'linux-arm64-keycloak' 'extra' $null
    @{ projects = @(@{ project = $project; executionStatus = 'terminated'; exitCode = $null }) } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $timings
    Assert-Summary 'linux-arm64-keycloak' 'unavailable' $null

    Write-Output 'Passed Keycloak native failure summary checks.'
} finally {
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
