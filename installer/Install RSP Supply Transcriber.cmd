@echo off
rem Installs or updates RSP Supply Transcriber for this Windows user (no admin rights needed).
echo Installing RSP Supply Transcriber. Please keep this window open until setup finishes.
echo.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
echo.
pause
