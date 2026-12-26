<#
.SYNOPSIS
    Stages self-contained Release x64 binaries for Hydrogen, Uranium Docs, and AutoWatcher and creates
    Desktop & Start Menu shortcuts with custom multi-resolution icons.
#>
[CmdletBinding()]
param(
    [switch]$BackupPrevious,
    [switch]$UpdateStartupShortcut
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$HydrogenBuild    = Join-Path $RepoRoot "Hydrogen\bin\x64\Release\net8.0-windows10.0.19041.0\win-x64"
$UraniumBuild     = Join-Path $RepoRoot "UraniumDocs\bin\x64\Release\net8.0-windows10.0.19041.0\win-x64"
$AutoWatcherBuild = Join-Path $RepoRoot "AutoWatcher\bin\x64\Release\net8.0-windows10.0.19041.0\win-x64"

$HydrogenExeSrc    = Join-Path $HydrogenBuild "Hydrogen.exe"
$UraniumExeSrc     = Join-Path $UraniumBuild "UraniumDocs.exe"
$AutoWatcherExeSrc = Join-Path $AutoWatcherBuild "AutoWatcher.exe"
$PdfiumSrc         = Join-Path $UraniumBuild "pdfium.dll"

if (-not (Test-Path $HydrogenExeSrc)) {
    throw "Hydrogen Release x64 build not found at '$HydrogenExeSrc'. Run: dotnet build Hydrogen/Hydrogen.csproj -c Release -p:Platform=x64"
}
if (-not (Test-Path $UraniumExeSrc)) {
    throw "UraniumDocs Release x64 build not found at '$UraniumExeSrc'. Run: dotnet build UraniumDocs/UraniumDocs.csproj -c Release -p:Platform=x64"
}
if (-not (Test-Path $PdfiumSrc)) {
    throw "pdfium.dll not found in UraniumDocs Release output '$UraniumBuild'."
}

$SuiteRoot        = Join-Path $env:LOCALAPPDATA "HydrogenSuite"
$HydrogenStage    = Join-Path $SuiteRoot "Hydrogen"
$UraniumStage     = Join-Path $SuiteRoot "UraniumDocs"
$AutoWatcherStage = Join-Path $SuiteRoot "AutoWatcher"

Write-Host "Staging self-contained suite into $SuiteRoot..." -ForegroundColor Cyan
if ($BackupPrevious -and (Test-Path $HydrogenStage)) {
    $HydrogenV2Bak = Join-Path $SuiteRoot "Hydrogen-v2-backup"
    if (-not (Test-Path $HydrogenV2Bak)) {
        New-Item -ItemType Directory -Path $HydrogenV2Bak -Force | Out-Null
        $null = & robocopy $HydrogenStage $HydrogenV2Bak /MIR /R:1 /W:1 /NFL /NDL /NJH /NJS
        if ($LASTEXITCODE -ge 8) {
            throw "Failed to create Hydrogen-v2-backup (robocopy exit code $LASTEXITCODE)."
        }
        Write-Host "Saved previous Hydrogen binaries to: $HydrogenV2Bak" -ForegroundColor DarkGray
    }
}
New-Item -ItemType Directory -Path $HydrogenStage -Force | Out-Null
New-Item -ItemType Directory -Path $UraniumStage -Force | Out-Null

# Sync Release x64 outputs cleanly (using robocopy /MIR with retry=1 to stay fast; exit codes 0-7 = success)
$null = & robocopy $HydrogenBuild $HydrogenStage /MIR /R:1 /W:1 /NFL /NDL /NJH /NJS
if ($LASTEXITCODE -ge 8) {
    throw "Failed to stage Hydrogen binaries (robocopy exit code $LASTEXITCODE). Close any running Hydrogen.exe and retry."
}

$null = & robocopy $UraniumBuild $UraniumStage /MIR /R:1 /W:1 /NFL /NDL /NJH /NJS
if ($LASTEXITCODE -ge 8) {
    throw "Failed to stage Uranium Docs binaries (robocopy exit code $LASTEXITCODE). Close any running UraniumDocs.exe and retry."
}

$HasAutoWatcher = Test-Path $AutoWatcherExeSrc
if ($HasAutoWatcher) {
    New-Item -ItemType Directory -Path $AutoWatcherStage -Force | Out-Null
    $null = & robocopy $AutoWatcherBuild $AutoWatcherStage /MIR /R:1 /W:1 /NFL /NDL /NJH /NJS
    if ($LASTEXITCODE -ge 8) {
        throw "Failed to stage AutoWatcher binaries (robocopy exit code $LASTEXITCODE). Close any running AutoWatcher.exe and retry."
    }
}

$HydrogenExe    = Join-Path $HydrogenStage "Hydrogen.exe"
$HydrogenIco    = Join-Path $HydrogenStage "Assets\Hydrogen.ico"
$UraniumExe     = Join-Path $UraniumStage "UraniumDocs.exe"
$UraniumIco     = Join-Path $UraniumStage "Assets\UraniumDocs.ico"
$AutoWatcherExe = Join-Path $AutoWatcherStage "AutoWatcher.exe"
$AutoWatcherIco = Join-Path $AutoWatcherStage "Assets\AutoWatcher.ico"

# Preserve %LocalAppData%\Hydrogen\hydrogen.db untouched
$DbPath = Join-Path $env:LOCALAPPDATA "Hydrogen\hydrogen.db"
if (Test-Path $DbPath) {
    Write-Host "Preserved existing suite database: $DbPath" -ForegroundColor DarkGray
}

$DesktopDir   = [Environment]::GetFolderPath("DesktopDirectory")
$StartMenuDir = Join-Path ([Environment]::GetFolderPath("StartMenu")) "Programs\Hydrogen Suite"
New-Item -ItemType Directory -Path $StartMenuDir -Force | Out-Null

$WScript = New-Object -ComObject WScript.Shell

function New-AppShortcut {
    param(
        [string]$ShortcutPath,
        [string]$TargetExe,
        [string]$WorkDir,
        [string]$IconPath,
        [string]$Description,
        [string]$Arguments = ""
    )
    $lnk = $WScript.CreateShortcut($ShortcutPath)
    $lnk.TargetPath = $TargetExe
    $lnk.Arguments = $Arguments
    $lnk.WorkingDirectory = $WorkDir
    $lnk.Description = $Description
    if (Test-Path $IconPath) {
        $lnk.IconLocation = "$IconPath,0"
    }
    $lnk.Save()
}

# Desktop Shortcuts
New-AppShortcut -ShortcutPath (Join-Path $DesktopDir "Hydrogen.lnk") `
                -TargetExe $HydrogenExe -WorkDir $HydrogenStage -IconPath $HydrogenIco `
                -Description "Hydrogen - Low-RAM File Explorer & Study Vault"

New-AppShortcut -ShortcutPath (Join-Path $DesktopDir "Uranium Docs.lnk") `
                -TargetExe $UraniumExe -WorkDir $UraniumStage -IconPath $UraniumIco `
                -Description "Uranium Docs - Low-RAM PDF Reader, Highlighter & Editor"

# Start Menu Shortcuts
New-AppShortcut -ShortcutPath (Join-Path $StartMenuDir "Hydrogen.lnk") `
                -TargetExe $HydrogenExe -WorkDir $HydrogenStage -IconPath $HydrogenIco `
                -Description "Hydrogen - Low-RAM File Explorer & Study Vault"

New-AppShortcut -ShortcutPath (Join-Path $StartMenuDir "Uranium Docs.lnk") `
                -TargetExe $UraniumExe -WorkDir $UraniumStage -IconPath $UraniumIco `
                -Description "Uranium Docs - Low-RAM PDF Reader, Highlighter & Editor"

if ($HasAutoWatcher) {
    New-AppShortcut -ShortcutPath (Join-Path $DesktopDir "AutoWatcher.lnk") `
                    -TargetExe $AutoWatcherExe -WorkDir $AutoWatcherStage -IconPath $AutoWatcherIco `
                    -Description "AutoWatcher - Background File Organizer & Rule Engine"

    New-AppShortcut -ShortcutPath (Join-Path $StartMenuDir "AutoWatcher.lnk") `
                    -TargetExe $AutoWatcherExe -WorkDir $AutoWatcherStage -IconPath $AutoWatcherIco `
                    -Description "AutoWatcher - Background File Organizer & Rule Engine"

    if ($UpdateStartupShortcut) {
        $StartupDir = [Environment]::GetFolderPath("Startup")
        New-AppShortcut -ShortcutPath (Join-Path $StartupDir "Hydrogen Auto-Watcher.lnk") `
                        -TargetExe $AutoWatcherExe -WorkDir $AutoWatcherStage -IconPath $AutoWatcherIco `
                        -Arguments "--background" `
                        -Description "AutoWatcher - Background File Organizer"
        Write-Host "Updated Windows Startup shortcut to launch AutoWatcher.exe --background" -ForegroundColor DarkGray
    }
}

Write-Host "Successfully staged Hydrogen, Uranium Docs, and AutoWatcher and created Desktop + Start Menu shortcuts!" -ForegroundColor Green
