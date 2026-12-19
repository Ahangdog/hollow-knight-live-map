@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

if exist "%~dp0HKLiveMap.exe" (
    "%~dp0HKLiveMap.exe" --open %*
    exit /b %ERRORLEVEL%
)

if exist "%~dp0..\..\HKLiveMap.exe" (
    "%~dp0..\..\HKLiveMap.exe" --open %*
    exit /b %ERRORLEVEL%
)

set "APP_PY=%~dp0app\server.py"
if not exist "%APP_PY%" set "APP_PY=%~dp0..\..\app\server.py"

where python >nul 2>nul
if %ERRORLEVEL% neq 0 (
    echo [ERROR] Python 3 not found. Please install Python 3.10+ or use HKLiveMap.exe from GitHub Releases.
    pause
    exit /b 1
)

python -c "import PIL" >nul 2>nul
if %ERRORLEVEL% neq 0 (
    echo Installing Pillow...
    python -m pip install --user "Pillow>=10.0.0"
)

python "%APP_PY%" --open %*
pause
