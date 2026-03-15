param(
    [string]$TargetRoot = "$env:LOCALAPPDATA\MarvinsAIRA\XTTS"
)

$ErrorActionPreference = "Stop"

function Write-Info($msg) {
    Write-Host "[INFO] $msg"
}

function Write-WarnMsg($msg) {
    Write-Host "[WARN] $msg" -ForegroundColor Yellow
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $scriptDir

Write-Info "Source XTTS folder : $scriptDir"
Write-Info "Target runtime     : $TargetRoot"

if (!(Test-Path $TargetRoot)) {
    throw "Target runtime folder does not exist: $TargetRoot"
}

# folders we NEVER want to overwrite
$excludedDirs = @(
    "model",
    "python\Lib\site-packages",
    "python\Scripts",
    "__pycache__",
    ".git",
    ".vs"
)

# files we skip
$excludedFiles = @(
    "maira-xtts-bootstrap-v1.zip",
    "build-bootstrap-zip.ps1",
    "sync-to-maira-runtime.ps1",
    "Thumbs.db",
    ".DS_Store"
)

function ShouldSkipDir($path) {
    foreach ($d in $excludedDirs) {
        if ($path -like "*$d*") {
            return $true
        }
    }
    return $false
}

Write-Info "Syncing files..."

Get-ChildItem $scriptDir -Recurse -File | ForEach-Object {

    $relative = $_.FullName.Substring($scriptDir.Length + 1)

    if ($excludedFiles -contains $_.Name) { return }

    if (ShouldSkipDir $relative) { return }

    $dest = Join-Path $TargetRoot $relative
    $destDir = Split-Path $dest -Parent

    if (!(Test-Path $destDir)) {
        New-Item -ItemType Directory -Path $destDir -Force | Out-Null
    }

    Copy-Item $_.FullName $dest -Force
}

Write-Host ""
Write-Host "===================================="
Write-Host "XTTS runtime sync complete"
Write-Host "Target: $TargetRoot"
Write-Host "===================================="
Write-Host ""