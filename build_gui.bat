@echo off
call "C:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools\VC\Auxiliary\Build\vcvars64.bat"
cd /d "C:\Users\Pedro Sanhueza\pedro-audio-recorder"
if not exist build mkdir build

rem The recorder runs in the background; close it so its files can be replaced.
if exist "build\RSP Supply Transcriber.exe" start "" /wait "build\RSP Supply Transcriber.exe" --quit
if exist build\pedro-audio-recorder.exe start "" /wait build\pedro-audio-recorder.exe --quit
taskkill /im RSPTranscripts.exe >nul 2>&1

rem Capture core (C++): system audio + microphone -> WAV, plus the per-source file for the transcript.
cl /nologo /std:c++20 /EHsc /O2 /Iinclude /c src\audio_core.cpp /Fo:build\audio_core.obj
cl /nologo /std:c++20 /EHsc /O2 /Iinclude /c src\main_windows.cpp /Fo:build\main_windows.obj
link /nologo /SUBSYSTEM:CONSOLE build\main_windows.obj build\audio_core.obj ole32.lib avrt.lib mmdevapi.lib /OUT:build\pedro-audio-recorder-core.exe

rem Live transcription worker (Python, Windows speech recognition) next to the exe.
copy /y transcriber\live_transcriber.py build\live_transcriber.py >nul

rem The app (WPF): recorder + live transcript + history in one window.
dotnet build app\RSPAudioRecorder.csproj -c Release -o build -nologo -v q

rem Launcher the RSP Supply browser extension uses to open the app (native messaging host, no prompt).
dotnet build launcher\RSPTranscriberLauncher.csproj -c Release -o build -nologo -v q

rem The app was renamed from pedro-audio-recorder.exe: remove the old copy (the core keeps its name).
for %%f in (exe dll pdb deps.json runtimeconfig.json) do if exist build\pedro-audio-recorder.%%f del build\pedro-audio-recorder.%%f

rem Isolated Windows Live Captions custom-host research probe (no UI, no recorder-pipeline changes).
dotnet build research\LiveCaptionsCustomHost\LiveCaptionsCustomHost.csproj -c Release -o build -nologo -v q
