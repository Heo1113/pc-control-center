@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0autostart.ps1" %*
set code=%errorlevel%
pause
exit /b %code%
