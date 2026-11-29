@echo off
rem Doctor Dudu's formal benchmark (read-only). It builds the strict read-only app (no change code at all), then:
rem   1. opens and closes Doctor Dudu 10 times to time a cold start (to the first drawn window);
rem   2. opens it once more and scans the box you added 20 times, opens the Memory panel twice,
rem      then waits 60 seconds idle to measure CPU and memory. Then it closes by itself.
rem Only numbers are saved, to a new folder under Documents\DoctorDudu-bench. Nothing on any box is changed.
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
echo Building the read-only app...
dotnet build src\DoctorDudu.Desktop -c Release -p:ReadOnly=true -o bench-app > run-build.txt 2>&1
if errorlevel 1 (
  echo BUILD FAILED - details in run-build.txt
  pause
  exit /b 1
)
for /f %%t in ('powershell -NoProfile -Command "Get-Date -Format yyyyMMdd-HHmmss"') do set "STAMP=%%t"
set "OUT=%USERPROFILE%\Documents\DoctorDudu-bench\run-%STAMP%"
mkdir "%OUT%"
set "APP=bench-app\DoctorDudu.exe"
echo Cold start, 10 times...
for /l %%i in (1,1,10) do (
  start "" /wait "%APP%" --bench-out "%OUT%" --bench-coldstart
)
echo Scanning 20 times, then 60 seconds idle. Please leave the PC alone for about two minutes...
start "" /wait "%APP%" --bench-out "%OUT%" --bench-runs 20
echo Done. Results are in %OUT%
pause
