@echo off
setlocal
if "%~1"=="" (
  echo Drag the folder containing SRFAddin.dll onto this BAT file.
  pause
  exit /b 1
)
set "TARGET=%~1"
if not exist "%TARGET%\SRFAddin.dll" (
  echo SRFAddin.dll was not found in: %TARGET%
  pause
  exit /b 2
)
if not exist "%TARGET%\Icons" mkdir "%TARGET%\Icons"
copy /Y "%~dp0Icons\SRF_To_DXF_*.png" "%TARGET%\Icons\" >nul
if errorlevel 1 (echo Icon copy failed.& pause & exit /b 3)
echo TO DXF icons copied to "%TARGET%\Icons"
echo Close and restart SOLIDWORKS before checking the new icon.
pause
