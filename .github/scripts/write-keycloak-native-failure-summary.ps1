<#
.SYNOPSIS
Projects the failed Keycloak coverage collection into a small CI diagnostic.
.DESCRIPTION
Use the collection path selected by this run and the matching Keycloak producer from
the workflow's native coverage inventory. The summary contains the declared producer and selected project, a
recognized execution status, an integer exit code, and up to twenty distinct failing
Keycloak test methods from that project's managed JUnit result in the collection root.
The inventory lists the exact admissible test namespaces for each project. Selection
prefers the first declared project with a nonzero exit, then the first terminated
project, then the first declared project. Failed method names require a nonzero exit.
Theory arguments and failure text stay local. Missing or unreadable inputs leave the
corresponding diagnostic fields empty.
#>
param(
    [Parameter(Mandatory)] [string] $CollectionDirectory,
    [Parameter(Mandatory)] [string] $ProducerId,
    [Parameter(Mandatory)] [string] $InventoryJson,
    [Parameter(Mandatory)] [string] $OutputPath
)

$ErrorActionPreference = 'Stop'
$inventory = ConvertFrom-Json -InputObject $InventoryJson -AsHashtable -Depth 16
if ($inventory -isnot [Collections.IDictionary] -or $inventory['producers'] -isnot [array]) {
    throw 'The native coverage inventory is invalid.'
}
$producerEntries = @($inventory['producers'] | Where-Object {
    $_ -is [Collections.IDictionary] -and $_['id'] -is [string] -and $_['id'] -ceq $ProducerId
})
if ($ProducerId -cnotmatch '\A[a-z0-9]+(?:-[a-z0-9]+)*\z' -or $producerEntries.Count -ne 1 -or
    $producerEntries[0]['keycloak'] -isnot [bool] -or !$producerEntries[0]['keycloak']) {
    throw 'The selected producer must identify exactly one Keycloak producer in the native coverage inventory.'
}
$declaredProjects = $producerEntries[0]['testProjects']
if ($declaredProjects -isnot [array] -or $declaredProjects.Count -lt 1 -or $declaredProjects.Count -gt 2) {
    throw 'The selected Keycloak producer must declare one or two test projects.'
}
$namespaceInventory = $inventory['keycloakFailureSummaryNamespaces']
foreach ($projectPath in $declaredProjects) {
    if ($projectPath -isnot [string] -or $projectPath -cnotmatch '\AAuth/(?:[A-Za-z0-9][A-Za-z0-9_.-]*/)+[A-Za-z0-9][A-Za-z0-9_.-]*\.csproj\z') {
        throw 'The selected Keycloak producer must declare repository-relative test project paths under Auth.'
    }
    if ($namespaceInventory -isnot [Collections.IDictionary] -or
        $namespaceInventory[$projectPath] -isnot [array] -or $namespaceInventory[$projectPath].Count -eq 0) {
        throw 'Each selected Keycloak project must declare failure-summary namespaces.'
    }
    foreach ($testNamespace in $namespaceInventory[$projectPath]) {
        if ($testNamespace -isnot [string] -or $testNamespace.Length -gt 128 -or
            $testNamespace -cnotmatch '\A[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*\z') {
            throw 'The selected Keycloak project has an invalid failure-summary namespace.'
        }
    }
}

# Only the trusted workflow inventory defines the timing status allowlist.
$projectExecutionStatuses = $inventory['projectExecutionStatuses']
$terminatedProjectExecutionStatus = $inventory['terminatedProjectExecutionStatus']
if ($projectExecutionStatuses -isnot [array] -or $projectExecutionStatuses.Count -eq 0 -or
    $terminatedProjectExecutionStatus -isnot [string]) {
    throw 'The native coverage inventory has an invalid execution status declaration.'
}
$statusNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($name in $projectExecutionStatuses) {
    if ($name -isnot [string] -or $name.Length -gt 64 -or $name -cnotmatch '\A[a-z]+(?:-[a-z]+)*\z' -or
        !$statusNames.Add($name)) {
        throw 'The native coverage inventory has an invalid execution status declaration.'
    }
}
if (!$statusNames.Contains($terminatedProjectExecutionStatus)) {
    throw 'The native coverage inventory has an invalid execution status declaration.'
}

$primaryProject = $declaredProjects[0]

function Read-TimingInput([string] $CollectionDirectory) {
    $path = Join-Path $CollectionDirectory 'timings.json'
    try {
        $item = Get-Item -LiteralPath $path -ErrorAction Stop
    } catch {
        return $null
    }
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -gt 1MB) {
        return $null
    }

    try {
        $json = Get-Content -LiteralPath $item.FullName -Raw -ErrorAction Stop
    } catch {
        return $null
    }
    try {
        return (ConvertFrom-Json -InputObject $json -AsHashtable -Depth 64 -ErrorAction Stop)
    } catch {
        return $null
    }
}

function Select-TimingProject {
    param(
        $Timings,
        [string[]] $DeclaredProjects,
        [string] $PrimaryProject,
        [Collections.Generic.HashSet[string]] $StatusNames,
        [string] $TerminatedProjectExecutionStatus
    )
    if ($Timings -isnot [Collections.IDictionary] -or $Timings['projects'] -isnot [array]) { return $null }

    $primary = $null
    $terminated = $null
    foreach ($declaredProject in $DeclaredProjects) {
        $entries = @($Timings['projects'] | Where-Object {
            $_ -is [Collections.IDictionary] -and $_['project'] -ceq $declaredProject
        })
        if ($entries.Count -ne 1) { continue }

        $entry = $entries[0]
        $rawExitCode = $entry['exitCode']
        $exitCode = if (($rawExitCode -is [int] -or $rawExitCode -is [long]) -and
            $rawExitCode -ge [int]::MinValue -and $rawExitCode -le [int]::MaxValue) {
            [int] $rawExitCode
        } else { $null }
        $status = $entry['executionStatus']
        $executionStatus = if ($status -is [string] -and $StatusNames.Contains($status)) {
            $status
        } else { 'unavailable' }
        $candidate = @{
            project = $declaredProject
            timing = $entry
            exitCode = $exitCode
            executionStatus = $executionStatus
            hasNonzeroExit = $null -ne $exitCode -and $exitCode -ne 0
        }
        if ($candidate.hasNonzeroExit) {
            return $candidate
        }
        if ($executionStatus -ceq $TerminatedProjectExecutionStatus) {
            $terminated ??= $candidate
        }
        if ($declaredProject -ceq $PrimaryProject) {
            $primary = $candidate
        }
    }
    return $terminated ?? $primary
}

function Get-FailedTestMethods($Project, [string] $CollectionDirectory, [string[]] $AllowedNamespaces) {
    $reports = @($Project['testResults'] | Where-Object {
        $_ -is [Collections.IDictionary] -and $_['format'] -is [string] -and $_['format'] -ceq 'junit' -and
        $_['parserStatus'] -cin @('available', 'parsed')
    })
    if ($reports.Count -ne 1) { return }
    # The managed reference names the report. Admit only a bounded XML filename in the collection root.
    $reportName = $reports[0]['path']
    if ($reportName -isnot [string] -or $reportName -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9_.-]{0,250}\.xml\z') { return }
    try {
        $file = Get-Item -LiteralPath (Join-Path $CollectionDirectory $reportName) -ErrorAction Stop
    } catch {
        return
    }
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $file.Length -le 0 -or $file.Length -gt 2MB) { return }

    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $settings.MaxCharactersInDocument = 2MB
    $reader = $null
    try {
        $reader = [Xml.XmlReader]::Create($file.FullName, $settings)
        $document = [Xml.XmlDocument]::new()
        $document.Load($reader)
    } catch {
        return
    } finally {
        if ($null -ne $reader) {
            try { $reader.Dispose() } catch { }
        }
    }

    $namespaceAlternatives = ($AllowedNamespaces | ForEach-Object { [regex]::Escape($_) }) -join '|'
    $classPattern = '\A(?:' + $namespaceAlternatives + ')\.[A-Za-z_][A-Za-z0-9_]{0,95}\z'
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($case in $document.SelectNodes('/testsuites/testsuite/testcase[failure or error] | /testsuite/testcase[failure or error]')) {
        $className = $case.GetAttribute('classname')
        if ($className -cnotmatch $classPattern) { continue }
        if ($case.GetAttribute('name') -cmatch '\A([A-Za-z_][A-Za-z0-9_]{0,95})(?:\(|\z)') {
            $method = "$className.$($Matches[1])"
            if ($seen.Add($method)) { $method }
            if ($seen.Count -eq 20) { return }
        }
    }
}

$timings = Read-TimingInput -CollectionDirectory $CollectionDirectory
$selected = Select-TimingProject -Timings $timings -DeclaredProjects $declaredProjects -PrimaryProject $primaryProject `
    -StatusNames $statusNames -TerminatedProjectExecutionStatus $terminatedProjectExecutionStatus
$summaryProject = $primaryProject
$executionStatus = 'unavailable'
$exitCode = $null
$failedTestMethods = @()
if ($null -ne $selected) {
    $summaryProject = $selected.project
    $exitCode = $selected.exitCode
    $executionStatus = $selected.executionStatus
    if ($selected.hasNonzeroExit) {
        $allowedNamespaces = $namespaceInventory[$selected.project]
        $failedTestMethods = @(Get-FailedTestMethods -Project $selected.timing -CollectionDirectory $CollectionDirectory -AllowedNamespaces $allowedNamespaces)
    }
}

$summary = [ordered] @{
    schemaVersion = 2
    producerId = $ProducerId
    project = $summaryProject
    executionStatus = $executionStatus
    exitCode = $exitCode
    failedTestMethods = $failedTestMethods
}
$summary | ConvertTo-Json -Compress | Set-Content -LiteralPath $OutputPath -Encoding utf8NoBOM
