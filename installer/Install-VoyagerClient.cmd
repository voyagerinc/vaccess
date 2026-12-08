@echo off
title Voyager Remote Access - Laptop / Client Installer
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator privileges...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
setlocal
set "SCRIPT_DIR=%~dp0"
set "API_URL=https://vaccess.voyager.co.in"

if exist "%SCRIPT_DIR%voyager-install.env" (
    for /f "usebackq tokens=1,* delims==" %%A in ("%SCRIPT_DIR%voyager-install.env") do (
        if "%%A"=="API_URL" set "API_URL=%%B"
    )
)

echo ==================================================
echo   Voyager Remote Access - Laptop / Client Setup
echo   Cloud Server: %API_URL%
echo ==================================================
echo.
echo Installs the Voyager app and its background service on this PC so you can
echo connect to office PCs by Remote Desktop or VPN (shared folders).
echo This PC is NOT added as a managed device and needs no enrollment token.
echo.

powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%installer\Install-VoyagerAgent.ps1" -SourcePublishDir "%SCRIPT_DIR%publish" -ControlApiUrl "%API_URL%"
echo.
if %errorlevel% equ 0 (
    echo Setup completed. Open Start ^> Voyager Remote Access and sign in.
) else (
    echo Setup encountered an error. Check logs in C:\ProgramData\VoyagerRemoteAccess\logs
)
pause
