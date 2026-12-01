RSP Supply Transcriber: setup for an RSP Supply agent's PC
=======================================================

REQUIREMENT: Windows 11 with Windows speech recognition and the English (US) V10 speech pack
for the person who will record. Offline Whisper is NOT used (forbidden since 2026-12-01).
On a PC or account without V10 the setup stops and installs nothing.

1. Install the browser extension first (Brave or Chrome):
   - Open brave://extensions (or chrome://extensions) and turn on "Developer mode".
   - Click "Load unpacked" and choose  S:\browser-extensions\rsp-supply
     (the same folder as \\172.17.0.56\RSPShared\browser-extensions\rsp-supply).
   - Pin "RSP Supply" to the toolbar. Remove the old RSP Supply / Master Call / Internal Operations /
     Stock Check extensions if they are still there.

2. Install the Transcriber: double-click "Install RSP Supply Transcriber.cmd" in this folder.
   - Run as the person who will record. Keep the window open until setup finishes.
   - Setup prepares Python, checks that this Windows build is supported, and checks for
     English (US) V10. It registers speech packs already on the PC and downloads any missing
     Microsoft Spanish (Mexico) and Chinese (Simplified, Mainland China) packs.
   - The public English MSIX from Microsoft contains V9, so V10 has to come from Windows
     itself (turn on Live Captions once with Win+Ctrl+L and let it download English).
   - Running it again later updates the Transcriber.

3. In the extension: click RSP Supply, then the gear (Settings):
   - ChatGPT: Sign in with ChatGPT, then enter the code on the page that opens.
   - Follow-up email: Connect Outlook and accept the permission.

4. Test once: Settings in the Transcriber (gear) > Test mic and Play test sound. Both bars should move.

Uninstall: "Uninstall RSP Supply Transcriber.cmd" (keeps the transcripts in Music\RSP Supply Transcriber).
If anything fails, send %TEMP%\rsp-supply-transcriber-install.log and
%LOCALAPPDATA%\RSP-Audio-Recorder\app.log to the developers.
