@echo off
rem Doctor Dudu's formal benchmark (read-only). It builds the app, then:
rem   1. opens and closes Doctor Dudu 10 times to time a cold start (to the first drawn window);
rem   2. opens it once more and scans the box you added 20 times, opens the Memory panel twice,
rem      then waits 60 seconds idle to measure CPU and memory. Then it closes by itself.
rem Only numbers are saved, to Documents\DoctorDudu-bench. Nothing on any box is changed.
cd /d "%~dp0"
tasklist /fi "imagename eq DoctorDudu.exe" | find /i "DoctorDudu.exe" >nul
if not errorlevel 1 (
  echo Doctor Dudu is open. Close it first.
  pause
  exit /b 1
)
echo Running tests...
dotnet run --project tests\DoctorDudu.Tests -c Release > run-tests.txt 2>&1
if errorlevel 1 (
  echo TESTS FAILED - details in run-tests.txt
  pause
  exit /b 1
)
echo Building...
dotnet build src\DoctorDudu.Desktop -c Release > run-build.txt 2>&1
if errorlevel 1 (
  echo BUILD FAILED - details in run-build.txt
  pause
  exit /b 1
)
set "OUT=%USERPROFILE%\Documents\DoctorDudu-bench"
set "APP=src\DoctorDudu.Desktop\bin\Release\net10.0-windows\DoctorDudu.exe"
set "ADB="
if exist "%USERPROFILE%\Documents\platform-tools\adb.exe" set "ADB=%USERPROFILE%\Documents\platform-tools\adb.exe"
if not defined ADB if exist "%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe" set "ADB=%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe"
if not defined ADB (
  echo adb was not found in Documents\platform-tools.
  pause
  exit /b 1
)
set "ADB_SERVER_SOCKET="
set "ANDROID_ADB_SERVER_PORT="
set "ANDROID_ADB_SERVER_ADDRESS="
set "ANDROID_SERIAL="
set "ADB_VENDOR_KEYS="
set "ADB_TRACE="
set "ADB_LIBUSB="
set ADB_USB=0
set ADB_MDNS=0
set ADB_MDNS_AUTO_CONNECT=0
echo Cold start, 10 times...
for /l %%i in (1,1,10) do (
  "%ADB%" -P 5038 kill-server >nul 2>&1
  "%ADB%" -P 5038 start-server >nul 2>&1
  start "" /wait "%APP%" --adb "%ADB%" --bench-out "%OUT%" --bench-coldstart
)
echo Scanning 20 times, then 60 seconds idle. Please leave the PC alone for about two minutes...
"%ADB%" -P 5038 kill-server >nul 2>&1
"%ADB%" -P 5038 start-server >nul 2>&1
start "" /wait "%APP%" --adb "%ADB%" --bench-out "%OUT%" --bench-runs 20
echo Done. Results are in %OUT%
pause
