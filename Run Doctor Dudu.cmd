@echo off
rem Builds and starts Doctor Dudu. Live mode reads real boxes and cannot change them. Add --demo for the simulated boxes.
cd /d "%~dp0"
echo Running tests...
dotnet run --project tests\DoctorDudu.Tests -c Release > run-tests.txt 2>&1
findstr /C:"passed," run-tests.txt
echo Closing any running copy of Doctor Dudu...
taskkill /im DoctorDudu.exe /f >nul 2>&1
echo Building the app...
dotnet build src\DoctorDudu.Desktop -c Release > run-build.txt 2>&1
if errorlevel 1 (
  echo BUILD FAILED - details in run-build.txt
  pause
  exit /b 1
)
if /i "%~1"=="--demo" goto start
rem Live mode needs Google's adb (platform-tools), installed separately and never bundled.
set "ADB="
for %%A in (adb.exe) do if not "%%~$PATH:A"=="" set "ADB=%%~$PATH:A"
if not defined ADB if exist "%USERPROFILE%\Documents\platform-tools\adb.exe" set "ADB=%USERPROFILE%\Documents\platform-tools\adb.exe"
if not defined ADB if exist "%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe" set "ADB=%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe"
if not defined ADB (
  echo adb was not found. Install Android platform-tools into Documents\platform-tools.
) else (
  rem No automatic network discovery: Doctor Dudu only talks to boxes you add yourself.
  set ADB_MDNS_AUTO_CONNECT=0
  "%ADB%" start-server
)
:start
if /i "%~1"=="--demo" (
  start "" "src\DoctorDudu.Desktop\bin\Release\net10.0-windows\DoctorDudu.exe" --demo
) else (
  rem Diagnostics (read log, latest scan) go to a visible folder outside the repository.
  start "" "src\DoctorDudu.Desktop\bin\Release\net10.0-windows\DoctorDudu.exe" --diagnostics "%USERPROFILE%\Documents\DoctorDudu-diagnostics"
)
