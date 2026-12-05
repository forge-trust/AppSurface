<#
.SYNOPSIS
Creates a fresh runner directory for a packed receipt-reuse proof.
.DESCRIPTION
Preserves runner.temp on Unix and on Windows when its drive supports durable
receipt publication. Windows runners with a ReFS temp drive use the runner's
local application-data directory on a fixed NTFS drive. The packed proof still
validates the filesystem of the actual receipt handle before publication.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

function Test-FixedNtfsDrive([string]$Path) {
    if (-not [IO.Path]::IsPathFullyQualified($Path) -or -not [IO.Directory]::Exists($Path)) {
        return $false
    }
    $root = [IO.Path]::GetPathRoot($Path)
    if ($root -notmatch '^[A-Za-z]:[\\/]$') { return $false }

    # A junction or mounted folder can leave the drive named by the path.
    for ($directory = [IO.DirectoryInfo]::new($Path); $null -ne $directory; $directory = $directory.Parent) {
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $false }
    }

    $drive = [IO.DriveInfo]::new($root)
    return $drive.DriveType -eq [IO.DriveType]::Fixed -and $drive.DriveFormat -eq 'NTFS'
}

$parent = $env:RUNNER_TEMP
if ($IsWindows -and -not (Test-FixedNtfsDrive $parent)) {
    $parent = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    if (-not (Test-FixedNtfsDrive $parent)) {
        throw 'Packed receipt-reuse proof requires a writable directory on a fixed NTFS drive.'
    }
}

$path = Join-Path $parent "appsurface-packed-reuse-$([Guid]::NewGuid().ToString('N'))"
$root = New-Item -Path $path -ItemType Directory
$root.FullName.Replace('\', '/')
