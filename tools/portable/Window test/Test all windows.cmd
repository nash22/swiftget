@echo off
rem Opens every SwiftGet window with sample data and saves pictures in the Pictures folder here.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Test-Windows.ps1" %*
echo.
pause
