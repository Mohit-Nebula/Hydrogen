<#
.SYNOPSIS
    One-click rollback script to restore Hydrogen v2.0 Classic safely.
    - Stops Hydrogen gracefully if running.
    - Restores staged v2 binaries from %LOCALAPPDATA%\HydrogenSuite\Hydrogen-v2-backup.
    - Optionally restores %LOCALAPPDATA%\Hydrogen\hydrogen.db from hydrogen.db.v2.bak (-RestoreDb).
    - Switches HydrogenUiPhase in hydrogen.db back to "v2-classic" so even v3 binaries open v2 UI.
    - Prints the exact Git command if you also want to restore v2 source code.
#>
[CmdletBinding()]
param(
    [switch]$RestoreDb,
    [switch]$DryRun,
    [switch]$NoLaunch
)

$ErrorActionPreference = "Stop"

$SuiteRoot     = Join-Path $env:LOCALAPPDATA "HydrogenSuite"
$HydrogenStage = Join-Path $SuiteRoot "Hydrogen"
$HydrogenBak   = Join-Path $SuiteRoot "Hydrogen-v2-backup"
$DataDir       = Join-Path $env:LOCALAPPDATA "Hydrogen"
$DbPath        = Join-Path $DataDir "hydrogen.db"
$DbBakPath     = Join-Path $DataDir "hydrogen.db.v2.bak"

Write-Host "=== Hydrogen Rollback to v2.0 Classic ===" -ForegroundColor Cyan
Write-Host "Stage Dir   : $HydrogenStage"
Write-Host "Backup Dir  : $HydrogenBak (exists: $(Test-Path $HydrogenBak))"
Write-Host "Database    : $DbPath (exists: $(Test-Path $DbPath))"
Write-Host "DB Backup   : $DbBakPath (exists: $(Test-Path $DbBakPath))"

if (-not (Test-Path $HydrogenBak)) {
    Write-Warning "Binary backup folder '$HydrogenBak' not found."
    Write-Host "You can still force v2 UI on the current binary with: Hydrogen.exe --ui-phase=v2" -ForegroundColor Yellow
    if ($DryRun) { exit 0 }
}

if ($DryRun) {
    Write-Host "[DryRun] Would stop Hydrogen, restore v2 backup (if present), set HydrogenUiPhase='v2-classic', and relaunch." -ForegroundColor Green
    Write-Host "[DryRun] Source rollback command: git checkout v2.0.0-stable" -ForegroundColor DarkGray
    exit 0
}

# 1. Stop running Hydrogen gracefully
$running = Get-Process -Name "Hydrogen" -ErrorAction SilentlyContinue
if ($running) {
    $exePath = Join-Path $HydrogenStage "Hydrogen.exe"
    if (Test-Path $exePath) {
        Write-Host "Stopping running Hydrogen via --quit..." -ForegroundColor Yellow
        Start-Process -FilePath $exePath -ArgumentList "--quit" -NoNewWindow -ErrorAction SilentlyContinue | Out-Null
        Start-Sleep -Seconds 2
    }
    Get-Process -Name "Hydrogen" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
}

# 2. Restore v2 binary backup if available
if (Test-Path $HydrogenBak) {
    Write-Host "Restoring staged Hydrogen v2 binaries..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $HydrogenStage -Force | Out-Null
    $null = & robocopy $HydrogenBak $HydrogenStage /MIR /R:2 /W:1 /NFL /NDL /NJH /NJS
    if ($LASTEXITCODE -ge 8) {
        throw "Failed to restore Hydrogen v2 binaries (robocopy exit code $LASTEXITCODE)."
    }
    Write-Host "Restored v2 binaries successfully." -ForegroundColor Green
}

# 3. Optional DB restore
if ($RestoreDb) {
    if (Test-Path $DbBakPath) {
        $safetyCopy = "$DbPath.pre-rollback-$(Get-Date -Format 'yyyyMMdd-HHmmss').bak"
        if (Test-Path $DbPath) {
            Copy-Item $DbPath $safetyCopy -Force
            Write-Host "Saved current DB snapshot to: $safetyCopy" -ForegroundColor DarkGray
        }
        Remove-Item "$DbPath-wal", "$DbPath-shm" -Force -ErrorAction SilentlyContinue
        Copy-Item $DbBakPath $DbPath -Force
        Write-Host "Restored hydrogen.db from hydrogen.db.v2.bak." -ForegroundColor Green
    } else {
        Write-Warning "DB backup '$DbBakPath' not found; skipping DB restore."
    }
}

# 4. Also flip HydrogenUiPhase='v2-classic' via python sqlite3 if available (no extra deps)
if ((Test-Path $DbPath) -and (Get-Command python -ErrorAction SilentlyContinue)) {
    $pyCode = @"
import sqlite3, sys
con = sqlite3.connect(sys.argv[1], timeout=5)
con.execute("INSERT INTO Settings(Key, Value) VALUES('HydrogenUiPhase','v2-classic') ON CONFLICT(Key) DO UPDATE SET Value='v2-classic'")
con.commit()
con.close()
"@
    try {
        & python -c $pyCode $DbPath
        Write-Host "Updated HydrogenUiPhase='v2-classic' in hydrogen.db." -ForegroundColor Green
    } catch {
        Write-Warning "Could not update HydrogenUiPhase in DB (you can pass --ui-phase=v2)."
    }
}

# 5. Relaunch Hydrogen v2
if (-not $NoLaunch) {
    $exePath = Join-Path $HydrogenStage "Hydrogen.exe"
    if (Test-Path $exePath) {
        Write-Host "Launching Hydrogen v2 Classic..." -ForegroundColor Cyan
        Start-Process -FilePath $exePath -ArgumentList "--ui-phase=v2" | Out-Null
    }
}

Write-Host ""
Write-Host "Rollback complete!" -ForegroundColor Green
Write-Host "To also roll back source code: git checkout v2.0.0-stable" -ForegroundColor DarkGray
