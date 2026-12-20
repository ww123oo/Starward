<#
.SYNOPSIS
  Manual recovery helper for DBOZero Updater self-update.
  The app normally updates itself (SelfUpdateService: zip via
  --apply-update, Setup exe via a generated update-helper.bat).
  Use this script only when an update was interrupted and the app
  no longer starts, to restore the backup or apply a staging folder
  by hand. It never touches user data:
    %LOCALAPPDATA%\DBOZeroLauncher\  and  %LOCALAPPDATA%\Starward\
  and a portable data\ folder inside the install folder is kept.

.EXAMPLE
  # Restore the newest backup under the updates folder:
  powershell -ExecutionPolicy Bypass -File update-helper.ps1 -RestoreLatest

.EXAMPLE
  # Apply an extracted staging folder onto the install folder:
  powershell -ExecutionPolicy Bypass -File update-helper.ps1 `
    -StagingDir "$env:LOCALAPPDATA\DBOZeroLauncher\updates\v1.7.0\staging" `
    -TargetDir  "$env:LOCALAPPDATA\Programs\DBOZeroUpdater"
#>
[CmdletBinding()]
param(
    [string]$StagingDir,
    [string]$TargetDir = (Join-Path $env:LOCALAPPDATA 'Programs\DBOZeroUpdater'),
    [switch]$RestoreLatest,
    [switch]$NoRelaunch
)

$ErrorActionPreference = 'Stop'
$ExeName = 'Starward.exe'
$UpdatesRoot = Join-Path $env:LOCALAPPDATA 'DBOZeroLauncher\updates'

function Copy-Tree([string]$Source, [string]$Destination) {
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    Get-ChildItem -LiteralPath $Source -Force |
        Where-Object { $_.Name -ne 'data' } |
        ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination $Destination -Recurse -Force
        }
}

function Clear-Tree([string]$Dir) {
    Get-ChildItem -LiteralPath $Dir -Force |
        Where-Object { $_.Name -ne 'data' } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
}

function Normalize-Dir([string]$Dir) {
    $full = [IO.Path]::GetFullPath($Dir)
    $root = [IO.Path]::GetPathRoot($full)
    if ($full.Length -gt $root.Length) {
        $full = $full.TrimEnd('\', '/')
    }
    return $full
}

function Test-Overlap([string]$A, [string]$B) {
    # True when A and B are the same folder or one contains the other.
    $a = Normalize-Dir $A
    $b = Normalize-Dir $B
    if ($a.Equals($b, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    return $a.StartsWith($b.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -or
           $b.StartsWith($a.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
}

if ($RestoreLatest) {
    $backup = Get-ChildItem -LiteralPath $UpdatesRoot -Directory -ErrorAction SilentlyContinue |
        ForEach-Object { Join-Path $_.FullName 'backup' } |
        Where-Object { Test-Path (Join-Path $_ $ExeName) } |
        Sort-Object { (Get-Item $_).LastWriteTime } -Descending |
        Select-Object -First 1
    if (-not $backup) { throw "No backup with $ExeName found under $UpdatesRoot" }
    $StagingDir = $backup
    Write-Host "Restoring backup: $backup"
}

if (-not $StagingDir) { throw 'Pass -StagingDir <folder> or -RestoreLatest.' }
if (-not (Test-Path (Join-Path $StagingDir $ExeName))) {
    throw "$ExeName not found in staging folder: $StagingDir"
}

# Stage12: staging and target must not overlap (same folder or one inside
# the other). Clear-Tree below deletes everything in target except data\,
# so an overlapping staging folder would be deleted before it is copied.
# Abort before deleting anything. Drive roots are never valid targets.
$StagingDir = Normalize-Dir $StagingDir
$TargetDir = Normalize-Dir $TargetDir
if ($TargetDir.Equals([IO.Path]::GetPathRoot($TargetDir), [StringComparison]::OrdinalIgnoreCase)) {
    throw "TargetDir must not be a drive root: $TargetDir"
}
if (Test-Overlap $StagingDir $TargetDir) {
    throw "StagingDir and TargetDir overlap, refusing to delete anything: $StagingDir <-> $TargetDir"
}

if (-not (Test-Path $TargetDir)) {
    New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null
}

$running = Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($ExeName)) `
    -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($TargetDir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) }
if ($running) {
    throw "The app is still running from $TargetDir (PID $($running.Id -join ',')). Close it first; this script never kills it."
}

Write-Host "Applying $StagingDir -> $TargetDir (data\ preserved)"
Clear-Tree $TargetDir
Copy-Tree $StagingDir $TargetDir

$exe = Join-Path $TargetDir $ExeName
if (-not (Test-Path $exe)) { throw "Apply finished but $exe is missing." }
Write-Host 'Done.'
if (-not $NoRelaunch) { Start-Process -FilePath $exe -WorkingDirectory $TargetDir }
