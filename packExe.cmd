@echo off
setlocal
chcp 65001 >nul
title TestEngineer - Build Package
set "PACK_OPTIONS=-OpenOutput"
if /i "%~1"=="--no-pause" set "PACK_OPTIONS="
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\publish.ps1" %PACK_OPTIONS%
set "PACK_RESULT=%ERRORLEVEL%"
echo.
if not "%PACK_RESULT%"=="0" echo Build failed. See the error and log path above.
if /i not "%~1"=="--no-pause" pause
exit /b %PACK_RESULT%
