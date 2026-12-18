@echo off
setlocal EnableDelayedExpansion
title DBOZero Stage 2b: delete Core/GameInstall/Setup/Launcher projects
set "PKG=%~dp0"
set "ROOT=%CD%"
echo Stage 2b: delete Core/GameInstall/Setup/Launcher projects
echo Package : %PKG%
echo Clone   : %ROOT%
echo.
if not exist "%ROOT%\src\Starward\Starward.csproj" (
  echo ERROR: src\Starward\Starward.csproj not found in current folder.
  echo Run this bat from the Starward clone root folder.
  pause
  exit /b 1
)
git status --porcelain > "%TEMP%\dbozero_git_status.txt" 2>nul
for %%A in ("%TEMP%\dbozero_git_status.txt") do set GITSIZE=%%~zA
if not "%GITSIZE%"=="0" (
  echo WARNING: git working tree is not clean.
  echo Commit stage1 first, or the deletions cannot be undone cleanly.
  type "%TEMP%\dbozero_git_status.txt"
  set /p GO=Continue anyway? Type Y to continue:
  if /I not "!GO!"=="Y" (
    echo Aborted.
    pause
    exit /b 1
  )
)
echo Deleting files from stage2b\delete-list.txt ...
for /f "usebackq delims=" %%P in ("%PKG%stage2b\delete-list.txt") do (
  if exist "%ROOT%\%%P\" (
    rmdir /s /q "%ROOT%\%%P"
    echo   deleted dir  %%P
  ) else if exist "%ROOT%\%%P" (
    del /q "%ROOT%\%%P"
    echo   deleted file %%P
  ) else (
    echo   not found    %%P
  )
)
echo Copying overlay files ...
xcopy /E /Y /I "%PKG%stage2b\overlay\*" "%ROOT%\" >nul
if errorlevel 1 (
  echo ERROR: copy overlay failed.
  pause
  exit /b 1
)
echo Building ...
dotnet build src/Starward/Starward.csproj -c Debug -p:Platform=x64
if errorlevel 1 (
  echo.
  echo BUILD FAILED. Send the errors above to Naicha.
) else (
  echo.
  echo BUILD OK.
  echo EXE: %ROOT%\src\Starward\bin\x64\Debug\net11.0-windows10.0.26100.0\win-x64\Starward.exe
)
pause
endlocal
