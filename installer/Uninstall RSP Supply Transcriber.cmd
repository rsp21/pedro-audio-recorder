@echo off
rem Removes RSP Supply Transcriber for this Windows user. Transcripts in Music\RSP Supply Transcriber are kept.
set "APP=%LOCALAPPDATA%\Programs\RSP Supply Transcriber"
if exist "%APP%\RSP Supply Transcriber.exe" start "" /wait "%APP%\RSP Supply Transcriber.exe" --quit
timeout /t 3 /nobreak >nul
taskkill /im "RSP Supply Transcriber.exe" /f >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v "RSP Supply Transcriber" /f >nul 2>&1
schtasks /Delete /TN "RSP Supply Transcriber" /F >nul 2>&1
for %%B in ("Google\Chrome" "BraveSoftware\Brave-Browser" "Microsoft\Edge" "Chromium") do reg delete "HKCU\Software\%%~B\NativeMessagingHosts\com.rspsupply.transcriber" /f >nul 2>&1
rmdir /s /q "%APP%"
rmdir /s /q "%LOCALAPPDATA%\RSP Supply Transcriber"
del "%USERPROFILE%\Desktop\RSP Supply Transcriber.lnk" >nul 2>&1
del "%APPDATA%\Microsoft\Windows\Start Menu\Programs\RSP Supply Transcriber.lnk" >nul 2>&1
echo RSP Supply Transcriber was removed. Transcripts in Music\RSP Supply Transcriber were kept.
pause
