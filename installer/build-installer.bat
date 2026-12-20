@echo off
setlocal EnableDelayedExpansion
title DBOZero Updater - build Inno Setup installer
rem =====================================================================
rem build-installer.bat - publish (folder payload) + compile the Inno
rem Setup installer in one step.
rem
rem Usage (from the Starward clone root or the installer\ folder):
rem   build-installer.bat [version]
rem     version: e.g. 1.7.0 or 1.7.0-preview.2 (no leading v).
rem              Must match the GitHub Release tag you will publish.
rem
rem Requires Inno Setup 6.3 or newer (ISCC.exe). Download:
rem   https://jrsoftware.org/isdl.php
rem Output: artifacts\DBOZeroUpdater-Setup-<version>.exe (+ .sha256)
rem
rem NUGET_PACKAGES: keep it on a pure-ASCII path (e.g. C:\NuGetPackages)
rem when the Windows user name contains non-ASCII characters; see the
rem note in publish.bat. publish.bat handles the session default.
rem =====================================================================

set "VERSION=%~1"
if "%VERSION%"=="" set "VERSION=1.0.0"

set "ROOT=%CD%"
if not exist "%ROOT%\src\Starward\Starward.csproj" (
  if exist "%~dp0..\src\Starward\Starward.csproj" (
    pushd "%~dp0.."
    set "ROOT=!CD!"
    popd
  )
)
if not exist "%ROOT%\src\Starward\Starward.csproj" (
  echo ERROR: src\Starward\Starward.csproj not found.
  echo Run this bat from the Starward clone root folder.
  pause
  exit /b 1
)

rem Locate ISCC.exe: PATH first, then the default Inno Setup 6 folders.
set "ISCC="
where ISCC >nul 2>nul
if not errorlevel 1 set "ISCC=ISCC"
if "%ISCC%"=="" if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if "%ISCC%"=="" if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if "%ISCC%"=="" if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if "%ISCC%"=="" (
  echo ERROR: ISCC.exe not found. Install Inno Setup 6.3+ first:
  echo   https://jrsoftware.org/isdl.php
  pause
  exit /b 1
)
echo ISCC: %ISCC%

rem 1) Publish the folder payload + self-update zip (same version).
rem    Capture ERRORLEVEL immediately: any intervening "set" resets it to 0
rem    and would let a failed publish fall through to packaging a stale
rem    payload (stage12 audit fix).
set "DBO_NOPAUSE=1"
call "%~dp0publish.bat" %VERSION% folder
set "PUBLISH_RC=!ERRORLEVEL!"
set "DBO_NOPAUSE="
if not "!PUBLISH_RC!"=="0" (
  echo Publish step failed with code !PUBLISH_RC!, installer not built.
  pause
  exit /b !PUBLISH_RC!
)

rem 2) Compile the installer. Defines feed DBOZeroUpdater.iss.
set "PAYLOAD=%ROOT%\artifacts\publish\win-x64"
set "OUTDIR=%ROOT%\artifacts"
rem Remove stale installer outputs first so a failed compile can never
rem leave an old Setup exe that looks like this version's output.
if exist "%OUTDIR%\DBOZeroUpdater-Setup-%VERSION%.exe" del /q "%OUTDIR%\DBOZeroUpdater-Setup-%VERSION%.exe"
if exist "%OUTDIR%\DBOZeroUpdater-Setup-%VERSION%.exe.sha256" del /q "%OUTDIR%\DBOZeroUpdater-Setup-%VERSION%.exe.sha256"
echo.
echo Compiling installer ...
set "COREVER=%VERSION%"
for /f "tokens=1 delims=-" %%A in ("%VERSION%") do set "COREVER=%%A"
"%ISCC%" /DMyAppVersion=%VERSION% /DMyVersionInfoVersion=%COREVER%.0 /DSourceDir="%PAYLOAD%" /DOutputDir="%OUTDIR%" "%~dp0DBOZeroUpdater.iss"
if errorlevel 1 (
  echo.
  echo INNO COMPILE FAILED. Send the errors above to Naicha.
  pause
  exit /b 1
)

set "SETUP=%OUTDIR%\DBOZeroUpdater-Setup-%VERSION%.exe"
if not exist "%SETUP%" (
  echo ERROR: installer exe missing: %SETUP%
  pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -Command "$h=(Get-FileHash -Algorithm SHA256 '%SETUP%').Hash.ToLower(); Set-Content -Path '%SETUP%.sha256' -Value ($h + '  DBOZeroUpdater-Setup-%VERSION%.exe') -Encoding ascii"
if errorlevel 1 (
  echo ERROR: Get-FileHash failed for %SETUP%
  pause
  exit /b 1
)
if not exist "%OUTDIR%\DBOZeroUpdater-%VERSION%-win-x64.zip" (
  echo ERROR: self-update zip missing: %OUTDIR%\DBOZeroUpdater-%VERSION%-win-x64.zip
  pause
  exit /b 1
)
if not exist "%OUTDIR%\DBOZeroUpdater-%VERSION%-win-x64.zip.sha256" (
  echo ERROR: self-update zip sha256 missing: %OUTDIR%\DBOZeroUpdater-%VERSION%-win-x64.zip.sha256
  pause
  exit /b 1
)

echo.
echo DONE. Upload these to the GitHub Release (tag v%VERSION%):
echo   %SETUP%
echo   %SETUP%.sha256
echo   %OUTDIR%\DBOZeroUpdater-%VERSION%-win-x64.zip
echo   %OUTDIR%\DBOZeroUpdater-%VERSION%-win-x64.zip.sha256
pause
endlocal
