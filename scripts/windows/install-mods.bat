@echo off
chcp 65001 >nul
setlocal enabledelayedexpansion

echo === Hollow Knight Live Map - Windows Mod Installer ===
set "ROOT_DIR=%~dp0..\.."
if not exist "%ROOT_DIR%\prebuilt\plugins\HKLiveMapTelemetry.dll" (
    set "ROOT_DIR=%~dp0"
)
if not exist "%ROOT_DIR%\prebuilt\plugins\HKLiveMapTelemetry.dll" (
    echo [ERROR] Could not locate prebuilt\plugins\HKLiveMapTelemetry.dll
    pause
    exit /b 1
)

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference = 'Stop';" ^
  "$roots = @();" ^
  "foreach ($k in 'HKCU:\Software\Valve\Steam','HKLM:\SOFTWARE\WOW6432Node\Valve\Steam','HKLM:\SOFTWARE\Valve\Steam') {" ^
  "  if (Test-Path $k) {" ^
  "    $p = (Get-ItemProperty $k -ErrorAction SilentlyContinue).SteamPath;" ^
  "    if (-not $p) { $p = (Get-ItemProperty $k -ErrorAction SilentlyContinue).InstallPath }" ^
  "    if ($p) { $roots += $p }" ^
  "  }" ^
  "}" ^
  "$roots += 'C:\Program Files (x86)\Steam','C:\Program Files\Steam';" ^
  "$libs = @();" ^
  "foreach ($r in $roots | Select-Object -Unique) {" ^
  "  if (Test-Path $r) {" ^
  "    $libs += $r;" ^
  "    $vdf = Join-Path $r 'steamapps\libraryfolders.vdf';" ^
  "    if (Test-Path $vdf) {" ^
  "      $txt = Get-Content $vdf -Raw;" ^
  "      [regex]::Matches($txt, '\"path\"\s*\"([^\"]+)\"') | ForEach-Object { $libs += ($_.Groups[1].Value -replace '\\\\','\') }" ^
  "    }" ^
  "  }" ^
  "}" ^
  "$gameDir = $null;" ^
  "foreach ($l in $libs | Select-Object -Unique) {" ^
  "  $c = Join-Path $l 'steamapps\common\Hollow Knight';" ^
  "  if (Test-Path (Join-Path $c 'hollow_knight.exe')) { $gameDir = $c; break }" ^
  "}" ^
  "if (-not $gameDir) { $gameDir = Read-Host 'Enter your Hollow Knight installation folder' }" ^
  "if (-not (Test-Path $gameDir)) { throw \"Directory not found: $gameDir\" }" ^
  "Write-Host \"[1/2] Game directory: $gameDir\";" ^
  "if (-not (Test-Path (Join-Path $gameDir 'BepInEx\core\BepInEx.dll'))) {" ^
  "  Write-Host '[2/2] Downloading BepInEx 5 (win_x64)...';" ^
  "  $zip = Join-Path $env:TEMP 'bepinex_hk.zip';" ^
  "  Invoke-WebRequest -Uri 'https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.2/BepInEx_win_x64_5.4.23.2.zip' -OutFile $zip;" ^
  "  Expand-Archive -Path $zip -DestinationPath $gameDir -Force;" ^
  "  Remove-Item $zip -Force;" ^
  "} else { Write-Host '[2/2] BepInEx 5 already installed.' }" ^
  "$plugDir = Join-Path $gameDir 'BepInEx\plugins';" ^
  "New-Item -ItemType Directory -Force -Path $plugDir | Out-Null;" ^
  "Copy-Item -Force '%ROOT_DIR%\prebuilt\plugins\HKLiveMapTelemetry.dll' $plugDir;" ^
  "Copy-Item -Force '%ROOT_DIR%\prebuilt\plugins\HKBenchBossRespawn.dll' $plugDir;" ^
  "Write-Host '';" ^
  "Write-Host 'Done! Launch Hollow Knight via Steam and run start.bat (or HKLiveMap.exe).'"

pause
