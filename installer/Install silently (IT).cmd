@echo off
rem Same as "Install RSP Supply Transcriber.cmd" but nothing shows on screen (for IT / remote installs).
rem Run in the agent's own Windows session. Log: %TEMP%\rsp-supply-transcriber-install.log
powershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "%~dp0install.ps1" -Quiet
