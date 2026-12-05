<#
.SYNOPSIS
Restores and builds the repository evidence validator with locked dependencies.

.DESCRIPTION
Run this helper from a PowerShell workflow step after selecting that job's SDK.
It performs a locked restore followed by a Release build without restoring again,
then publishes the absolute validator DLL path through GITHUB_ENV for later steps.
A restore or build failure exits with dotnet's exit code and prevents consumers
from running.

.EXAMPLE
  - name: Build repository validation tool
    shell: pwsh
    run: ./.github/scripts/build-locked-validator.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if ([string]::IsNullOrWhiteSpace($env:GITHUB_WORKSPACE) -or [string]::IsNullOrWhiteSpace($env:GITHUB_ENV)) {
    throw 'The locked validator build helper requires GITHUB_WORKSPACE and GITHUB_ENV.'
}

$project = Join-Path $env:GITHUB_WORKSPACE 'tools/ForgeTrust.AppSurface.Evidence.Validation/ForgeTrust.AppSurface.Evidence.Validation.csproj'

dotnet restore $project --locked-mode
$restoreExitCode = $LASTEXITCODE
if ($restoreExitCode -ne 0) {
    exit $restoreExitCode
}

dotnet build $project --configuration Release --no-restore
$buildExitCode = $LASTEXITCODE
if ($buildExitCode -ne 0) {
    exit $buildExitCode
}

$targetPathOutput = @(dotnet msbuild $project -property:Configuration=Release -getProperty:TargetPath -nologo)
$targetPathExitCode = $LASTEXITCODE
if ($targetPathExitCode -ne 0) {
    exit $targetPathExitCode
}

$validatorPath = ($targetPathOutput -join [Environment]::NewLine).Trim()
if ([string]::IsNullOrWhiteSpace($validatorPath)) {
    throw 'MSBuild returned an empty validator TargetPath.'
}
if (-not (Test-Path -LiteralPath $validatorPath -PathType Leaf)) {
    throw "The validator DLL reported by MSBuild does not exist: $validatorPath"
}

"VALIDATOR_DLL=$validatorPath" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8NoBOM
