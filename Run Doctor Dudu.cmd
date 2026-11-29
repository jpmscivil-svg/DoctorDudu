@echo off
rem Builds and starts Doctor Dudu. Live mode reads boxes you add and changes one only after you confirm.
rem Add --demo for the simulated boxes.
rem Doctor Dudu starts its own adb itself (Google's platform-tools in Documents\platform-tools, never from PATH):
rem it checks the files are signed by Google and are the ones you approved, then runs adb as its own child on
rem port 5038 with USB and network discovery off. It never stops any other adb.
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
if /i "%~1"=="--demo" (
  start "" "src\DoctorDudu.Desktop\bin\Release\net10.0-windows\DoctorDudu.exe" --demo
) else (
  start "" "src\DoctorDudu.Desktop\bin\Release\net10.0-windows\DoctorDudu.exe"
)
