@echo off
rem DD-119 FIRST PHYSICAL TEST - ONE step on ONE app on ONE box, only after you approved it (report 26).
rem Doctor Dudu must be closed. The other box must be unplugged. Run "off" first; "on" is a separate run you approve again.
rem Nothing is retried. If the result is not Done, stop and tell Claude.
cd /d "%~dp0"
tasklist /fi "imagename eq DoctorDudu.exe" | find /i "DoctorDudu.exe" >nul
if not errorlevel 1 (
  echo Doctor Dudu is open. Close it first.
  pause
  exit /b 1
)
echo Building the first-test runner...
dotnet build tools\DoctorDudu.FirstTest -c Release > run-firsttest-build.txt 2>&1
if errorlevel 1 (
  echo BUILD FAILED - details in run-firsttest-build.txt
  pause
  exit /b 1
)
set /p "BOX=Box address (Mi Box A only): "
set /p "PKG=App id (as agreed): "
set /p "STEP=Step - type off or on: "
if "%BOX%"=="" exit /b 1
if "%PKG%"=="" exit /b 1
dotnet tools\DoctorDudu.FirstTest\bin\Release\net10.0-windows\DoctorDudu.FirstTest.dll --address "%BOX%" --package "%PKG%" --step "%STEP%"
pause
