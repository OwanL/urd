@echo off
setlocal
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0scripts\portable.ps1" -Action Package
exit /b %errorlevel%
