@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Update-Portable.ps1" %*
echo.
pause
