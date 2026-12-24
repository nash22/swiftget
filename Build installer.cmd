@echo off
rem Builds the SwiftGet installer and portable zip into the "dist" folder. See Build-Installer.ps1 for options.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Build-Installer.ps1" %*
echo.
pause
