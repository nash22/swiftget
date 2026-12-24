@echo off
rem Starts the SwiftGet you built and writes troubleshoot-report.txt. See Troubleshoot.ps1.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Troubleshoot.ps1" %*
echo.
pause
