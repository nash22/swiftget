@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Build-SwiftGet.ps1" -PatchOnly %*
echo.
pause
