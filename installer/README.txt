RSP Supply Transcriber: setup for an RSP Supply agent's PC
=======================================================

REQUIREMENT: x64 Windows 11 with a supported Live Captions backend and the English (US)
V10 speech pack registered for the person who will record.

1. Install the browser extension first (Brave or Chrome):
   - Open brave://extensions (or chrome://extensions) and turn on "Developer mode".
   - Click "Load unpacked" and choose  S:\browser-extensions\rsp-supply
     (the same folder as \\172.17.0.56\RSPShared\browser-extensions\rsp-supply).
   - Pin "RSP Supply" to the toolbar. Remove the old RSP Supply / Master Call / Internal Operations /
     Stock Check extensions if they are still there.

2. Install the Transcriber: double-click "Install RSP Supply Transcriber.cmd" in this folder.
   - Run as the person who will record. Keep the window open until setup finishes.
   - Setup verifies the Windows caption backend and English (US) V10 using the shipped app.
     It registers speech packs already staged on the PC and downloads any missing
     Microsoft Spanish (Mexico) and Chinese (Simplified, Mainland China) packs.
   - If V10 is missing, regular setup opens Windows Live Captions and waits for the
     English (United States) download. Select English (United States) and approve
     the download if Windows prompts. The Microsoft public English ZIP contains V9.
   - For unattended installation with a missing V10 pack, place the original Microsoft
     x64 V10 MSIX at speech-packs\English-US-V10.msix alongside install.ps1, or call
     install.ps1 -Quiet -EnglishPackSource with the package path or HTTPS URL.
     If the x64 Microsoft.VCLibs.140.00 framework is missing and cannot be registered
     from Windows package storage, put the Microsoft framework at speech-packs\VCLibs-x64.appx.
   - Setup stops before changing the installed app if the Windows backend is unsupported
     or English V10 fails verification. Other languages remain optional.
   - Running it again later updates the Transcriber.

IT can run install.ps1 -CheckOnly to verify the current user without installing dependencies
or changing the app. Exit codes: 0 ready or installed, 20 unsupported Windows/backend,
21 missing or failed runtime, 22 missing or failed V10 install, 23 V10 recognition check
failed, 1 another setup error.

3. In the extension: click RSP Supply, then the gear (Settings):
   - ChatGPT: Sign in with ChatGPT, then enter the code on the page that opens.
   - Follow-up email: Connect Outlook and accept the permission.

4. Test once: Settings in the Transcriber (gear) > Test mic and Play test sound. Both bars should move.

Uninstall: "Uninstall RSP Supply Transcriber.cmd" (keeps the transcripts in Music\RSP Supply Transcriber).
If anything fails, send %TEMP%\rsp-supply-transcriber-install.log and
%LOCALAPPDATA%\RSP-Audio-Recorder\app.log to the developers.
