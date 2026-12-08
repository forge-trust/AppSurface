<#
.SYNOPSIS
Selects and verifies the exact .NET SDK for a workflow checkout.

.DESCRIPTION
Writes a roll-forward-disabled global.json in the checkout's parent directory.
The helper runs dotnet from the checkout so SDK resolution finds that parent pin.

.PARAMETER ExpectedSdkVersion
The exact SDK version that dotnet --version must report.

.PARAMETER CheckoutDirectory
The workflow checkout directory used to locate the parent pin and run dotnet.

.PARAMETER FailureMessage
The caller-specific diagnostic used when dotnet cannot select the exact SDK.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string] $ExpectedSdkVersion,

    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string] $CheckoutDirectory,

    [Parameter()]
    [ValidateNotNullOrEmpty()]
    [string] $FailureMessage = 'Coverage SDK selection failed'
)

$ErrorActionPreference = 'Stop'

$checkoutPath = (Resolve-Path -LiteralPath $CheckoutDirectory).Path
$checkoutParent = Split-Path -Parent $checkoutPath
$selection = @{ sdk = @{ version = $ExpectedSdkVersion; rollForward = 'disable' } }
$selection | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $checkoutParent 'global.json')

Push-Location -LiteralPath $checkoutPath
try {
    try {
        $versionOutput = & dotnet --version
        $dotnetExitCode = $LASTEXITCODE
        $selectedVersion = [string] $versionOutput
    }
    catch {
        throw $FailureMessage
    }

    if ($dotnetExitCode -ne 0 -or $selectedVersion.Trim() -ne $ExpectedSdkVersion) {
        throw $FailureMessage
    }
}
finally {
    Pop-Location
}
