@echo off
rem Put this next to SwiftGet.exe and double-click it. Writes troubleshoot-report.txt and opens it in Notepad.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Troubleshoot-Portable.ps1" %*
echo.
pause
