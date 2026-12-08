<#
.SYNOPSIS
Creates a fresh scratch root for a hosted native evidence job.

.DESCRIPTION
Uses the runner temporary directory on Unix. On Windows, selects a fixed NTFS
volume because the packed storage, coverage, and reuse proofs exercise native
write-through metadata publication. The runner's local application data is the
fallback when its temporary volume lacks that guarantee. The validator still
performs its native filesystem checks.

Publishes the root as APPSURFACE_NATIVE_SCRATCH.
Windows child processes also get a private TEMP and TMP under that root.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$scratchParent = $env:RUNNER_TEMP
if ($IsWindows) {
    $scratchParent = $null
    foreach ($candidateName in @('RUNNER_TEMP', 'LOCALAPPDATA')) {
        $candidate = [Environment]::GetEnvironmentVariable($candidateName)
        $description = "Native evidence scratch candidate $candidateName"
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            Write-Host "$description rejected because it is unset or blank."
            continue
        }
        if (![System.IO.Path]::IsPathFullyQualified($candidate)) {
            Write-Host "$description rejected because the path is not fully qualified."
            continue
        }
        if (!(Test-Path -LiteralPath $candidate -PathType Container)) {
            Write-Host "$description rejected because the path is not an existing directory."
            continue
        }
        $directory = Get-Item -LiteralPath $candidate
        $ancestor = $directory
        while ($null -ne $ancestor -and !($ancestor.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
            $ancestor = $ancestor.Parent
        }
        if ($null -ne $ancestor) {
            Write-Host "$description rejected because the path or an ancestor is a reparse point."
            continue
        }

        $driveRoot = [System.IO.Path]::GetPathRoot($directory.FullName)
        if ($driveRoot -notmatch '^[a-z]:\\$') {
            Write-Host "$description rejected because the path has no local drive letter."
            continue
        }
        $drive = [System.IO.DriveInfo]::new($driveRoot)
        if (!$drive.IsReady) {
            Write-Host "$description rejected because its drive is not ready."
            continue
        }
        if ($drive.DriveType -ne [System.IO.DriveType]::Fixed) {
            Write-Host "$description rejected because its drive type is $($drive.DriveType), expected Fixed."
            continue
        }
        $format = $drive.DriveFormat
        if ($format -ne 'NTFS') {
            Write-Host "$description rejected because its filesystem is $format, expected NTFS."
            continue
        }
        Write-Host "$description selected on fixed $format drive $driveRoot."
        $scratchParent = $directory.FullName
        break
    }
    if ($null -eq $scratchParent) {
        throw 'Native evidence needs a local NTFS scratch directory. Neither RUNNER_TEMP nor LOCALAPPDATA qualifies.'
    }
}

$scratch = Join-Path $scratchParent "as-native-$env:GITHUB_RUN_ID-$env:GITHUB_RUN_ATTEMPT"
New-Item -ItemType Directory -Path $scratch | Out-Null
if ($IsWindows) {
    $processTemp = Join-Path $scratch 'tmp'
    New-Item -ItemType Directory -Path $processTemp | Out-Null
    @("TEMP=$processTemp", "TMP=$processTemp") |
        Out-File -LiteralPath $env:GITHUB_ENV -Append -Encoding utf8NoBOM
}
"APPSURFACE_NATIVE_SCRATCH=$scratch" | Out-File -LiteralPath $env:GITHUB_ENV -Append -Encoding utf8NoBOM
