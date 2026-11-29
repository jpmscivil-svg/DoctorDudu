@echo off
rem Builds and starts the Doctor Dudu G1 demo. Simulated devices only; touches no real device.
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
start "" "src\DoctorDudu.Desktop\bin\Release\net10.0-windows\DoctorDudu.exe"
