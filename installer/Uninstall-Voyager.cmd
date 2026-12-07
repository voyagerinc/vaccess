@echo off
rem Voyager Uninstaller: removes Voyager Remote Access (VPN) and/or the RDP Server Manager.
rem Double-click it; it asks for administrator rights.
net session >nul 2>&1
if %errorlevel% neq 0 (
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)
set "SCRIPT=%~dp0Uninstall-Voyager.ps1"
if not exist "%SCRIPT%" set "SCRIPT=%~dp0installer\Uninstall-Voyager.ps1"
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" %*
echo.
pause
