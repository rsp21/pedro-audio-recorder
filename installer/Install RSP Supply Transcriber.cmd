@echo off
rem Installs or updates RSP Supply Transcriber for this Windows user.
echo Installing RSP Supply Transcriber. Please keep this window open until setup finishes.
echo.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
set "SETUP_EXIT=%ERRORLEVEL%"
echo.
pause
exit /b %SETUP_EXIT%
