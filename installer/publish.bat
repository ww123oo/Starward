@echo off
setlocal EnableDelayedExpansion
title DBOZero Updater - publish (self-contained win-x64)
rem =====================================================================
rem publish.bat - build the release payload for the Inno installer and
rem for the in-app self-update zip.
rem
rem Usage (run from the Starward clone root, or from installer\ folder):
rem   publish.bat [version] [folder|single]
rem     version : release version WITHOUT the leading v, e.g. 1.7.0
rem               or 1.7.0-preview.2. It is written into the assembly
rem               (Version / AssemblyVersion / FileVersion /
rem               InformationalVersion) so SelfUpdateService can compare
rem               it against the GitHub Release tag. Keep it in sync
rem               with the tag (tag v1.7.0  <->  publish.bat 1.7.0).
rem     folder  : (default) self-contained folder publish. This is the
rem               payload for Inno Setup and for the self-update zip.
rem     single  : PublishSingleFile experiment. NOT recommended for
rem               WinUI 3 (resource/PRI and native dll extraction
rem               issues); output goes to a separate folder and is
rem               never used by the installer or self-update.
rem
rem Output:
rem   artifacts\publish\win-x64\                 folder payload
rem   artifacts\DBOZeroUpdater-<ver>-win-x64.zip self-update asset
rem   artifacts\DBOZeroUpdater-<ver>-win-x64.zip.sha256
rem
rem NUGET_PACKAGES note: if your Windows user name contains non-ASCII
rem characters, the default NuGet cache path breaks cswinrt during
rem WinUI builds. Keep NUGET_PACKAGES on a pure-ASCII path, e.g.:
rem   setx NUGET_PACKAGES C:\NuGetPackages
rem This script only sets it for the current session when it is unset.
rem =====================================================================

set "VERSION=%~1"
set "MODE=%~2"
if "%VERSION%"=="" set "VERSION=1.0.0"
if "%MODE%"=="" set "MODE=folder"

rem Core numeric version for AssemblyVersion/FileVersion (strip -preview.x)
set "COREVER=%VERSION%"
for /f "tokens=1 delims=-" %%A in ("%VERSION%") do set "COREVER=%%A"
rem AssemblyVersion needs 4 numeric parts; append .0 when only 3 are given
set "ASMVER=%COREVER%.0"

rem Locate clone root: script may live in installer\ under the root,
rem or be copied next to src\ directly.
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
  if not "%DBO_NOPAUSE%"=="1" pause
  exit /b 1
)

where dotnet >nul 2>nul
if errorlevel 1 (
  echo ERROR: dotnet not found in PATH. Install the .NET SDK first.
  if not "%DBO_NOPAUSE%"=="1" pause
  exit /b 1
)

if "%NUGET_PACKAGES%"=="" (
  set "NUGET_PACKAGES=C:\NuGetPackages"
  echo NOTE: NUGET_PACKAGES was unset, using C:\NuGetPackages for this session.
  echo       Persist it with: setx NUGET_PACKAGES C:\NuGetPackages
)
echo NuGet cache: %NUGET_PACKAGES%
echo Version    : %VERSION%  (assembly %ASMVER%)
echo Mode       : %MODE%
echo Clone root : %ROOT%
echo.

set "OUTDIR=%ROOT%\artifacts\publish\win-x64"
if /I "%MODE%"=="single" set "OUTDIR=%ROOT%\artifacts\publish\win-x64-single"

rem Stage12: clean the publish output dir first so files from an older
rem publish (or a stray portable data\ folder) can never leak into the
rem installer payload or the self-update zip. OUTDIR is always the fixed
rem artifacts\publish\win-x64[-single] path under the clone root.
if exist "%OUTDIR%" (
  echo Cleaning previous publish output: %OUTDIR%
  rd /s /q "%OUTDIR%"
  if exist "%OUTDIR%" (
    echo ERROR: could not clean %OUTDIR% - close anything using it and retry.
    if not "%DBO_NOPAUSE%"=="1" pause
    exit /b 1
  )
)
rem Remove stale release assets for this version so a failed publish
rem never leaves an old zip that could be uploaded by mistake.
if /I not "%MODE%"=="single" (
  if exist "%ROOT%\artifacts\DBOZeroUpdater-%VERSION%-win-x64.zip" del /q "%ROOT%\artifacts\DBOZeroUpdater-%VERSION%-win-x64.zip"
  if exist "%ROOT%\artifacts\DBOZeroUpdater-%VERSION%-win-x64.zip.sha256" del /q "%ROOT%\artifacts\DBOZeroUpdater-%VERSION%-win-x64.zip.sha256"
)

set "EXTRA="
if /I "%MODE%"=="single" (
  set "EXTRA=-p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true"
  echo WARNING: single-file mode is experimental for WinUI 3 and is
  echo          NOT used by the Inno installer or the self-update zip.
  echo.
)

echo Publishing self-contained win-x64 ...
dotnet publish "%ROOT%\src\Starward\Starward.csproj" -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true -p:PublishTrimmed=false -p:PublishReadyToRun=false -p:DebugType=None -p:DebugSymbols=false -p:Version=%VERSION% -p:AssemblyVersion=%ASMVER% -p:FileVersion=%ASMVER% -p:InformationalVersion=%VERSION% %EXTRA% -o "%OUTDIR%"
if errorlevel 1 (
  echo.
  echo PUBLISH FAILED. Send the errors above to Naicha.
  if not "%DBO_NOPAUSE%"=="1" pause
  exit /b 1
)

if not exist "%OUTDIR%\Starward.exe" (
  echo ERROR: publish finished but Starward.exe is missing in %OUTDIR%
  if not "%DBO_NOPAUSE%"=="1" pause
  exit /b 1
)
echo.
echo Publish OK: %OUTDIR%\Starward.exe

if /I "%MODE%"=="single" (
  echo Single-file output only; skipping zip packaging.
  if not "%DBO_NOPAUSE%"=="1" pause
  endlocal
  exit /b 0
)

rem Stage12: a portable data\ folder must never enter the self-update
rem zip (or the Inno payload, which uses the same OUTDIR): it holds user
rem data, and ApplyUpdate preserves the installed data\ in place.
rem OUTDIR was cleaned before publish, so this only fires if the build
rem itself produced one - remove it and verify before packaging.
if exist "%OUTDIR%\data" (
  echo Removing data folder from publish output so it is not packaged.
  rd /s /q "%OUTDIR%\data"
  if exist "%OUTDIR%\data" (
    echo ERROR: could not remove %OUTDIR%\data - refusing to package.
    if not "%DBO_NOPAUSE%"=="1" pause
    exit /b 1
  )
)

rem Zip the folder payload as the self-update asset (exe at zip root),
rem then write the .sha256 sidecar SelfUpdateService verifies against.
set "ZIP=%ROOT%\artifacts\DBOZeroUpdater-%VERSION%-win-x64.zip"
echo Packaging %ZIP% ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Compress-Archive -Path (Get-ChildItem -LiteralPath '%OUTDIR%' | Where-Object { $_.Name -ne 'data' } | ForEach-Object { $_.FullName }) -DestinationPath '%ZIP%' -Force"
if errorlevel 1 (
  echo ERROR: Compress-Archive failed.
  if not "%DBO_NOPAUSE%"=="1" pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -Command "$h=(Get-FileHash -Algorithm SHA256 '%ZIP%').Hash.ToLower(); Set-Content -Path '%ZIP%.sha256' -Value ($h + '  DBOZeroUpdater-%VERSION%-win-x64.zip') -Encoding ascii"
if errorlevel 1 (
  echo ERROR: Get-FileHash failed.
  if not "%DBO_NOPAUSE%"=="1" pause
  exit /b 1
)

echo.
echo DONE. Release assets:
echo   %ZIP%
echo   %ZIP%.sha256
echo   %OUTDIR%  (folder payload for build-installer.bat)
if not "%DBO_NOPAUSE%"=="1" pause
endlocal
