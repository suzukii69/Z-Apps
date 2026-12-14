@echo off
rem Installs the SyncSamurai Pro Device Backup Agent for this Windows user (no administrator rights needed).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Agent.ps1" %*
if errorlevel 1 (echo. & echo Installation failed. & pause & exit /b 1)
echo.
pause
