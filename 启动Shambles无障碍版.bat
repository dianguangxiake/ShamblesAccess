@echo off
setlocal EnableExtensions
if /i "%~1"=="--check" (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0ShamblesAccess\Launch_Shambles_Access.ps1" -Check
    exit /b %ERRORLEVEL%
)
if /i "%~1"=="--direct" (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0ShamblesAccess\Launch_Shambles_Access.ps1" -Direct
    if errorlevel 1 (
        pause
        exit /b 1
    )
    exit /b 0
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0ShamblesAccess\Launch_Shambles_Access.ps1"
if errorlevel 1 (
    pause
    exit /b 1
)
exit /b 0
