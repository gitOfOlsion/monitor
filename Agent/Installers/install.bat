@echo off
:: ═══════════════════════════════════════════════════════════════
:: Peripheral Monitor Agent — Installer Launcher
:: Right-click this file → "Run as administrator"
:: ═══════════════════════════════════════════════════════════════

:: Check for admin rights
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator privileges...
    set "PM_SELF=%~f0"
    powershell -NoProfile -Command "Start-Process -FilePath $env:PM_SELF -Verb RunAs"
    exit /b
)

:: Run the PowerShell installer from the same directory as this batch file
cd /d "%~dp0"
echo.
echo ══════════════════════════════════════════════════
echo   Peripheral Monitor Agent — Installing...
echo ══════════════════════════════════════════════════
echo.

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
set "RC=%errorlevel%"

echo.
echo ══════════════════════════════════════════════════
if "%RC%"=="0" (
    echo   Done. You can close this window.
) else (
    echo   Installation failed with exit code %RC%.
)
echo ══════════════════════════════════════════════════
echo.
pause
exit /b %RC%
