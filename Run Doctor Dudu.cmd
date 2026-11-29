@echo off
rem Builds and starts Doctor Dudu. Live mode reads boxes you add and changes one only after you confirm.
rem Add --demo for the simulated boxes.
cd /d "%~dp0"
tasklist /fi "imagename eq DoctorDudu.exe" | find /i "DoctorDudu.exe" >nul
if not errorlevel 1 (
  echo Doctor Dudu is still open. Close it first, so nothing it is doing is cut off.
  pause
  exit /b 1
)
echo Running tests...
dotnet run --project tests\DoctorDudu.Tests -c Release > run-tests.txt 2>&1
if errorlevel 1 (
  findstr /C:"FAIL" /C:"passed," run-tests.txt
  echo TESTS FAILED - Doctor Dudu was not started. Details in run-tests.txt
  pause
  exit /b 1
)
findstr /C:"passed," run-tests.txt
echo Building the app...
dotnet build src\DoctorDudu.Desktop -c Release > run-build.txt 2>&1
if errorlevel 1 (
  echo BUILD FAILED - details in run-build.txt
  pause
  exit /b 1
)
if /i "%~1"=="--demo" goto start
rem Live mode needs Google's adb (platform-tools), installed separately and never bundled. Never taken from PATH.
set "ADB="
if exist "%USERPROFILE%\Documents\platform-tools\adb.exe" set "ADB=%USERPROFILE%\Documents\platform-tools\adb.exe"
if not defined ADB if exist "%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe" set "ADB=%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe"
if not defined ADB (
  echo adb was not found. Install Android platform-tools into Documents\platform-tools.
  goto start
)
rem Doctor Dudu's own adb server on port 5038 (never the shared 5037 that Android Studio uses):
rem no USB, no automatic network discovery. Doctor Dudu checks this exact adb.exe is the one listening.
set ADB_USB=0
set ADB_MDNS=0
set ADB_MDNS_AUTO_CONNECT=0
"%ADB%" -P 5038 start-server
:start
if /i "%~1"=="--demo" (
  start "" "src\DoctorDudu.Desktop\bin\Release\net10.0-windows\DoctorDudu.exe" --demo
) else (
  start "" "src\DoctorDudu.Desktop\bin\Release\net10.0-windows\DoctorDudu.exe" --adb "%ADB%" --diagnostics "%USERPROFILE%\Documents\DoctorDudu-diagnostics"
)
