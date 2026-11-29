@echo off
rem G4c gate L6: a READ-ONLY boot check of ONE box you name (you agreed to this for Mi Box A only).
rem Doctor Dudu reads that box (a normal scan plus two small reads), changes nothing, and saves only whether the box
rem shows its boot id to Doctor Dudu, and timings, to a new file under Documents\DoctorDudu-bench. It never saves the
rem boot id itself, the box's address, its app list or any identifier. Other boxes are not read.
cd /d "%~dp0"
tasklist /fi "imagename eq DoctorDudu.exe" | find /i "DoctorDudu.exe" >nul
if not errorlevel 1 (
  echo Doctor Dudu is open. Close it first.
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
set /p "BOX=Type the address of the box to check (only the one you agreed to), then press Enter: "
if "%BOX%"=="" exit /b 1
start "" /wait "src\DoctorDudu.Desktop\bin\Release\net10.0-windows\DoctorDudu.exe" --probe-boot "%BOX%" --bench-out "%USERPROFILE%\Documents\DoctorDudu-bench"
echo Done. The result is in Documents\DoctorDudu-bench (boot-check-*.json).
pause
