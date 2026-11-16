@echo off
cd /d "%~dp0"
"%~dp0Worker\ShamblesAccess.Worker.exe" %*
pause

