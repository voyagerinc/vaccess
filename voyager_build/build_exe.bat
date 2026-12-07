@echo off
setlocal
cd /d "%~dp0"
if not exist "vendor\SumatraPDF.exe" (
 echo Downloading SumatraPDF for the client print agent...
 if not exist vendor mkdir vendor
 powershell -NoProfile -Command "Invoke-WebRequest 'https://www.sumatrapdfreader.org/dl/rel/3.6.1/SumatraPDF-3.6.1.zip' -OutFile vendor\s.zip -UseBasicParsing; Expand-Archive vendor\s.zip vendor\s -Force; Move-Item vendor\s\SumatraPDF-3.6.1-32.exe vendor\SumatraPDF.exe -Force; Remove-Item vendor\s, vendor\s.zip -Recurse -Force"
)
py -m pip install --upgrade pip pyinstaller
rem Version from APP_VERSION in voyager_license.py (raise it for every new build you publish)
py make_version_info.py
if errorlevel 1 goto fail
py -m PyInstaller --noconfirm --clean --onefile --windowed --uac-admin --version-file version_info.txt --add-data "vendor\SumatraPDF.exe;vendor" --add-data "vendor\SumatraPDF_LICENSE.txt;vendor" --name Voyager_RemoteApp_Server_Manager Voyager_RemoteApp_Server_Manager.py
if errorlevel 1 goto fail
py -m PyInstaller --noconfirm --clean --onefile --windowed --name Voyager_RemoteApp_Utility_Generator Voyager_RemoteApp_Utility_Generator.py
if errorlevel 1 goto fail
echo.
echo EXEs created in dist\
echo   Voyager_RemoteApp_Server_Manager.exe   (copy to the server - no Python needed)
echo   Voyager_RemoteApp_Utility_Generator.exe
pause
exit /b 0
:fail
echo Build failed.
pause
exit /b 1
