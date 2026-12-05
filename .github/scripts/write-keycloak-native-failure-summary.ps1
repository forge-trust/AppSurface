<#
.SYNOPSIS
Projects the failed Keycloak coverage collection into a small CI diagnostic.
.DESCRIPTION
Use the collection path selected by this run and the matching Keycloak producer from
the workflow's native coverage inventory. The summary contains the declared producer and selected project, a
recognized execution status, an integer exit code, and up to twenty distinct failing
Keycloak test methods from that project's managed JUnit result. The inventory lists the
exact admissible test namespaces for each project. When no nonzero exit is
observed, the first declared project remains selected. Theory arguments and failure
text stay local. Missing or unreadable inputs leave the corresponding diagnostic fields
empty.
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

$primaryProject = $declaredProjects[0]
$summary = [ordered] @{
    schemaVersion = 2
    producerId = $ProducerId
    project = $primaryProject
    executionStatus = 'unavailable'
    exitCode = $null
    failedTestMethods = @()
}

function Get-FailedTestMethods($Project, [string] $ProjectPath, [string[]] $AllowedNamespaces) {
    $projectName = [IO.Path]::GetFileNameWithoutExtension($ProjectPath)
    $namespaceAlternatives = ($AllowedNamespaces | ForEach-Object { [regex]::Escape($_) }) -join '|'
    $classPattern = '\A(?:' + $namespaceAlternatives + ')\.[A-Za-z_][A-Za-z0-9_]{0,95}\z'
    $reportPattern = '\Ajunit-coverage-[0-9]{1,4}-' + [regex]::Escape($projectName) + '-[a-f0-9]{8}\.xml\z'
    $reports = @($Project['testResults'] | Where-Object {
        $_ -is [Collections.IDictionary] -and $_['format'] -ceq 'junit' -and $_['parserStatus'] -cin @('available', 'parsed') -and
        $_['path'] -is [string] -and $_['path'] -cmatch $reportPattern
    })
    if ($reports.Count -ne 1) { return }
    $file = Get-Item -LiteralPath (Join-Path $CollectionDirectory $reports[0]['path'])
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $file.Length -gt 2MB) { return }

    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $settings.MaxCharactersInDocument = 2MB
    $reader = [Xml.XmlReader]::Create($file.FullName, $settings)
    try {
        $document = [Xml.XmlDocument]::new()
        $document.Load($reader)
    } finally {
        $reader.Dispose()
    }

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

try {
    $item = Get-Item -LiteralPath (Join-Path $CollectionDirectory 'timings.json')
    if (!$item.PSIsContainer -and !($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
        $item.Length -le 1MB) {
        $timings = Get-Content -LiteralPath $item.FullName -Raw | ConvertFrom-Json -AsHashtable -Depth 64
        $timingProjects = @($timings['projects'])
        $primary = $null
        $selected = $null
        foreach ($declaredProject in $declaredProjects) {
            $entries = @($timingProjects | Where-Object {
                $_ -is [Collections.IDictionary] -and $_['project'] -ceq $declaredProject
            })
            if ($entries.Count -ne 1) { continue }

            $entry = $entries[0]
            $rawExitCode = $entry['exitCode']
            $exitCode = if (($rawExitCode -is [int] -or $rawExitCode -is [long]) -and
                $rawExitCode -ge [int]::MinValue -and $rawExitCode -le [int]::MaxValue) {
                [int] $rawExitCode
            } else { $null }
            $candidate = @{
                project = $declaredProject
                timing = $entry
                exitCode = $exitCode
                failed = $null -ne $exitCode -and $exitCode -ne 0
            }
            if ($declaredProject -ceq $primaryProject) {
                $primary = $candidate
            }
            if ($candidate.failed) {
                $selected = $candidate
                break
            }
        }
        $selected ??= $primary
        if ($null -ne $selected) {
            $summary.project = $selected.project
            $summary.exitCode = $selected.exitCode
            $status = $selected.timing['executionStatus']
            if ($status -is [string] -and $status -cin @('pending', 'running', 'completed', 'terminated', 'skipped-after-terminal')) {
                $summary.executionStatus = $status
            }
            if ($selected.failed) {
                $allowedNamespaces = $namespaceInventory[$selected.project]
                $summary.failedTestMethods = @(Get-FailedTestMethods $selected.timing $selected.project $allowedNamespaces)
            }
        }
    }
} catch {
    # A failure can precede either report. Retain only the available bounded fields.
}

$summary | ConvertTo-Json -Compress | Set-Content -LiteralPath $OutputPath -Encoding utf8NoBOM
