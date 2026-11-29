@echo off
title Voyager Remote Access - Target Server / PC Installer
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator privileges...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
setlocal
set "SCRIPT_DIR=%~dp0"
set "API_URL=https://vaccess.voyager.co.in"
set "ENROLL_TOKEN="

if exist "%SCRIPT_DIR%voyager-install.env" (
    for /f "usebackq tokens=1,* delims==" %%A in ("%SCRIPT_DIR%voyager-install.env") do (
        if "%%A"=="API_URL" set "API_URL=%%B"
        if "%%A"=="ENROLL_TOKEN" set "ENROLL_TOKEN=%%B"
    )
)

echo ==================================================
echo   Voyager Remote Access - Server / Desktop Setup
echo   Cloud Server: %API_URL%
echo ==================================================
echo.

if "%ENROLL_TOKEN%"=="" (
    set /p ENROLL_TOKEN=Enter Enrollment Token from Voyager Portal: 
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%installer\Install-VoyagerAgent.ps1" -SourcePublishDir "%SCRIPT_DIR%publish" -ControlApiUrl "%API_URL%" -EnrollmentToken "%ENROLL_TOKEN%"
echo.
if %errorlevel% equ 0 (
    echo Setup completed successfully. This machine is now managed by Voyager Remote Access.
) else (
    echo Setup encountered an error. Check logs in C:\ProgramData\VoyagerRemoteAccess\logs
)
pause
