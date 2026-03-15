param(
    [string]$OutputZipName = "maira-xtts-bootstrap-v1.zip"
)

$ErrorActionPreference = "Stop"

function Write-Info($message) {
    Write-Host "[INFO] $message"
}

function Write-WarnMsg($message) {
    Write-Host "[WARN] $message" -ForegroundColor Yellow
}

$scriptDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($scriptDirectory)) {
    $scriptDirectory = (Get-Location).Path
}

Set-Location $scriptDirectory

Write-Info "Working directory: $scriptDirectory"

$requiredPaths = @(
    "bootstrap_manifest.json",
    "python\python.exe",
    "service\tts_service.py",
    "service\install_runtime.py",
    "service\requirements_bootstrap.txt"
)

foreach ($requiredPath in $requiredPaths) {
    $fullPath = Join-Path $scriptDirectory $requiredPath
    if (-not (Test-Path -LiteralPath $fullPath)) {
        throw "Required file missing: $requiredPath"
    }
}

$outputZipPath = Join-Path $scriptDirectory $OutputZipName

if (Test-Path -LiteralPath $outputZipPath) {
    Write-Info "Deleting existing zip: $outputZipPath"
    Remove-Item -LiteralPath $outputZipPath -Force
}

$tempRoot = Join-Path $env:TEMP ("maira_xtts_bootstrap_" + [guid]::NewGuid().ToString("N"))
$tempStage = Join-Path $tempRoot "stage"

Write-Info "Creating temp staging folder: $tempStage"
New-Item -ItemType Directory -Path $tempStage -Force | Out-Null

try {
    $excludeFileNames = @(
        $OutputZipName,
        "build-bootstrap-zip.ps1",
        "Thumbs.db",
        ".DS_Store"
    )

    $excludeDirectoryNames = @(
        "__pycache__",
        ".git",
        ".vs"
    )

    Write-Info "Copying bootstrap payload into temp staging folder..."

    Get-ChildItem -LiteralPath $scriptDirectory -Force | ForEach-Object {
        $item = $_

        if ($excludeFileNames -contains $item.Name) {
            Write-WarnMsg "Excluding file: $($item.Name)"
            return
        }

        if ($item.PSIsContainer -and ($excludeDirectoryNames -contains $item.Name)) {
            Write-WarnMsg "Excluding directory: $($item.Name)"
            return
        }

        $destinationPath = Join-Path $tempStage $item.Name
        Copy-Item -LiteralPath $item.FullName -Destination $destinationPath -Recurse -Force
    }

    Write-Info "Removing unwanted cache/junk files from staging copy..."

    Get-ChildItem -LiteralPath $tempStage -Recurse -Force -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -eq "__pycache__" } |
        Sort-Object FullName -Descending |
        ForEach-Object {
            Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
        }

    Get-ChildItem -LiteralPath $tempStage -Recurse -Force -File -ErrorAction SilentlyContinue |
        Where-Object {
            $_.Extension -in @(".pyc", ".pyo") -or
            $_.Name -in @("Thumbs.db", ".DS_Store")
        } |
        ForEach-Object {
            Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue
        }

    Add-Type -AssemblyName System.IO.Compression.FileSystem

    Write-Info "Creating zip: $outputZipPath"
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $tempStage,
        $outputZipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false
    )

    $zipFileInfo = Get-Item -LiteralPath $outputZipPath
    $zipSizeMb = [math]::Round($zipFileInfo.Length / 1MB, 2)

    Write-Host ""
    Write-Host "========================================"
    Write-Host "Bootstrap zip created successfully"
    Write-Host "Path : $outputZipPath"
    Write-Host "Size : $zipSizeMb MB"
    Write-Host "========================================"
    Write-Host ""

    Write-Info "Quick payload check:"
    $zip = [System.IO.Compression.ZipFile]::OpenRead($outputZipPath)
    try {
        $entriesToCheck = @(
            "bootstrap_manifest.json",
            "python/python.exe",
            "service/tts_service.py",
            "service/install_runtime.py",
            "service/requirements_bootstrap.txt"
        )

        foreach ($entryName in $entriesToCheck) {
            $entry = $zip.Entries | Where-Object { $_.FullName -eq $entryName }
            if ($null -eq $entry) {
                throw "Zip validation failed. Missing entry: $entryName"
            }
            Write-Info "Found in zip: $entryName"
        }
    }
    finally {
        $zip.Dispose()
    }

    Write-Host ""
    Write-Host "Ready to upload:"
    Write-Host $outputZipPath
    Write-Host ""
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Write-Info "Cleaning up temp folder..."
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}