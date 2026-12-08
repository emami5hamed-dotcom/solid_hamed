@echo off
cd /d "%~dp0"

echo ============================================
echo SRF Add-in - Build with Nesting
echo ============================================
echo.

if not exist "SRFAddin.cs" (
  echo ERROR: SRFAddin.cs was not found in this folder.
  pause
  exit /b 1
)

if not exist "SolidWorks.Interop.sldworks.dll" (
  echo ERROR: SolidWorks.Interop.sldworks.dll is missing.
  pause
  exit /b 1
)
if not exist "SolidWorks.Interop.swconst.dll" (
  echo ERROR: SolidWorks.Interop.swconst.dll is missing.
  pause
  exit /b 1
)
if not exist "SolidWorks.Interop.swpublished.dll" (
  echo ERROR: SolidWorks.Interop.swpublished.dll is missing.
  pause
  exit /b 1
)

C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:library /out:SRFAddin.dll /reference:SolidWorks.Interop.sldworks.dll /reference:SolidWorks.Interop.swconst.dll /reference:SolidWorks.Interop.swpublished.dll SRFAddin.cs

if errorlevel 1 (
  echo.
  echo BUILD FAILED. Copy the full errors and send them back.
  pause
  exit /b 1
)

echo.
echo BUILD SUCCEEDED. SRFAddin.dll was created.
pause
