@echo off
setlocal EnableExtensions
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Export_Release_Package.ps1" %*
if errorlevel 1 (
    pause
    exit /b 1
)
exit /b 0
