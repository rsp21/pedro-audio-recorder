# Pedro Audio Recorder

Small Windows 11 audio-only recorder for combining:

- WASAPI loopback from the active Windows render endpoint (the Poly BT700 playback path).
- WASAPI capture from the selected microphone endpoint (initially Poly BT700).
- Timestamp-aware software mixing into one WAV file.

This project does not use Stereo Mix, `Listen to this device`, OBS, a virtual audio driver, or Snipping Tool internals. It uses public Windows WASAPI/Media Foundation-compatible APIs and leaves Windows audio defaults unchanged.

## Current status

Initial implementation slice: portable mixer contract and test-first scaffolding. Windows endpoint enumeration/capture and WAV finalization are next.

## Intended acceptance

1. Start/stop without changing the default render or capture device.
2. Capture system playback through WASAPI loopback.
3. Capture Poly BT700 microphone independently.
4. Mix both sources with bounded gain and no clipping.
5. Produce a playable audio-only file.
6. Continue normal PC use during recording.

## Build target

The final executable targets Windows 11 x64 and will be built with the Visual Studio C++ toolchain or Windows SDK. The current Linux host does not have a Windows C++ toolchain installed, so native Windows compilation must be performed in a Windows build environment before endpoint deployment.

## The app

`build\RSP Supply Transcriber.exe` (desktop shortcut **RSP Supply Transcriber**) is one window that puts the transcript first. Your history is in a sidebar on the left, hidden by default. It runs in the background like the built-in Windows tools:

- **Start** opens a blank transcript for a new recording. **Stop** saves it to history. **Space** toggles recording. A recording ends automatically after **1 hour**, and the top bar counts down the last 5 minutes.
- By default only the transcript is kept. **Settings → Save an audio recording** also keeps `<name>.wav`. A transcript with audio gets a player bar and a play button inside each message to start from that point.
- **Ctrl+B** or the menu button shows and hides the history. **F2**, double-clicking a card, or clicking the title renames a transcript. The name replaces the start time on its card.
- History keeps a rolling 30 days of transcripts. Older recordings and any associated audio go to the Recycle Bin.
- Browser extension call events keep an existing recording running. A Zoom call ending can stop a call-started recording once its calls have ended. Manual recordings stop when you stop them or reach the recording limit.
- **Ctrl+Shift+Space** shows and hides the window. Closing or minimizing also hides it, as does **Esc**.
- It starts with Windows, hidden (**Settings → Start with Windows**). **Settings → Quit** closes it completely.
- Command line: `--background` starts it hidden, and `--quit` closes the running copy (`build_gui.bat` uses this before rebuilding).
- Renames and clears are appended to the `.transcript.jsonl` as `{"type":"title","title":…}` and `{"type":"clear"}` lines.

Build everything with `build_gui.bat`. It builds the C++ capture core (`--no-wav` captures without saving an audio file), copies the transcription worker, and builds the WPF app (`app/`, .NET 9) into `build\`.

## Installing on an agent's PC

`installer\publish.ps1` builds a self-contained package (no .NET runtime needed) and publishes it to
`S:\browser-extensions\RSP Supply Transcriber Setup` (`\\172.17.0.56\RSPShared\...`). The agent runs
**Install RSP Supply Transcriber.cmd** from there. Running it again updates
the Transcriber. The installer:
- copies the app to `%LOCALAPPDATA%\Programs\RSP Supply Transcriber`;
- verifies the Windows caption backend and the Windows user’s English (US) V10 speech pack;
- opens Windows Live Captions to obtain a missing V10 pack during visible setup. IT can provide the original signed x64 MSIX for unattended setup;
- creates Desktop / Start menu shortcuts and starts the app.

The app always starts with Windows (no opt-out) and links itself to the RSP Supply extension.
**Uninstall RSP Supply Transcriber.cmd** removes it and keeps the transcripts. The app doesn't run
directly from the network share (.NET refuses), only from the installed copy.

## Live transcript

The app feeds PC audio and microphone audio to separate instances of the selected Windows speech recognizer. The capture core writes both channels to a temporary sources file on the same timeline so the transcript can order messages by when they were spoken. The recorder removes the file after transcription.

- **Microphone** is always included. **Settings → Microphone** selects the input. **Windows default** uses the default communications device. **Test mic** and **Play test sound** show levels for both sources.
- **Audio file:** off by default. With **Settings → Save an audio recording**, the mix of both sources is also kept as `<name>.wav`, timed by the clock so silence keeps its real length. The core takes `--no-wav` to skip it.
- **Settings → Transcription language** selects English (United States), Spanish (Mexico), or Chinese (Simplified, Mainland China) for both sources in the next recording. Setup downloads missing Spanish and Chinese Windows packs on compatible Windows 11 builds. English uses V10 when Windows has it available for the signed-in user. Microsoft’s public x64 download contains V9. See [Microsoft’s speech pack downloads](https://support.microsoft.com/en-us/accessibility/windows/voice-access/troubleshooting-live-captions-or-voice-access-setup-issues).
- Windows speech recognition runs in a dedicated process using the Transcriber executable. Setup requires a verified x64 Windows 11 caption backend and English (US) V10 for the signed-in user.
- **Settings → PC diarization** labels and colors PC-audio text during recording. Text appears as Windows recognizes it, and speaker labels and colors follow as the analysis catches up. A low-priority local worker analyzes short, overlapping sections of PC audio using Sherpa-ONNX with pyannote segmentation and 3D-Speaker embeddings. Ambiguous utterances may stay unlabeled. The microphone keeps its own color.

- **Files:** each recording gets `<name>.transcript.jsonl` (the saved transcript, one line per segment, with its source) next to its `.wav`, in the transcripts folder. By default that is `RSP Supply Transcriber` in each Windows user's own Music folder (for example `C:\Users\<name>\Music\RSP Supply Transcriber`). **Settings → Transcripts folder → Change…** picks another folder and offers to move the existing transcripts there; **Use the default folder** goes back. Older versions saved in `Music\Audio Recorder`; that folder is moved on first start. While it is recording there is also a temporary `<name>.live.json`.
- **Transcript view:** recordings are grouped by day, with search across all of them. PC audio messages sit on the left and microphone messages sit on the right. **Copy transcript** includes each message’s start time and source, for example `[00:04] Microphone: …`.
- **Clear and delete** (right-click a card in the history): **Clear transcript** empties that transcript's text and keeps any audio. It appends a `{"type":"clear"}` line to the `.transcript.jsonl`, and everything before that line is ignored, so it also works on a live recording. **Delete** and **Delete all history…** move the recording's `.wav` and transcript files to the Recycle Bin. A recording in progress can't be deleted.
- **Automatic cleanup:** a transcript that finishes with no speech is discarded (to the Recycle Bin) unless it was emptied with Clear transcript. The history keeps the **20** newest transcripts; when a new one goes past that, the oldest go to the Recycle Bin with any audio.
- **Logs** are in `%LOCALAPPDATA%\RSP-Audio-Recorder\app.log`.

If you use speakers instead of a headset, the microphone also picks up the PC audio. Those lines then appear twice, once labelled Microphone and once labelled PC audio.
