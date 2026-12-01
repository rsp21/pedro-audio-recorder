"""Transcriber worker checks that need no speech pack (python tests\\test_live_transcriber.py).

1. The pending line is published with the time its first word was spoken (live.json "partialStarts"),
   so the viewer can place it among the final lines.
2. Whisper is gone for good: the worker has no Whisper code, does not import faster_whisper, and the
   installer installs nothing of it (Pedro, 2026-12-01: Whisper is forbidden).
3. The worker still starts when an older app build passes "--engine auto --model <dir>".
"""
import json
import os
import sys
import tempfile

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..")
sys.path.insert(0, os.path.join(ROOT, "transcriber"))
import live_transcriber as lt  # noqa: E402


def test_pending_line_publishes_its_start_time():
    with tempfile.TemporaryDirectory() as tmp:
        out = lt.Output(os.path.join(tmp, "call.wav"))
        out.set_partial("mic", "One two three", 9.0)
        assert out.partials["mic"] == "One two three"
        assert out.partial_starts["mic"] == 9.0, out.partial_starts
        out.publish()
        with open(out.live, encoding="utf-8") as f:
            live = json.load(f)
        assert live["partialStarts"] == {"mic": 9.0}
        out.set_partial("mic", "")
        assert "mic" not in out.partial_starts, "an empty line has no start"


def test_no_whisper_anywhere():
    assert "faster_whisper" not in sys.modules, "importing the worker must not load faster_whisper"
    for name in ("Streamer", "load_model", "prepare_offline_model", "stream_tracks", "WindowsCaptionUnavailable"):
        assert not hasattr(lt, name), f"{name} belongs to the removed Whisper engine"
    for rel in ("transcriber/live_transcriber.py", "installer/install.ps1", "app/Recorder.cs", "app/AppSettings.cs"):
        with open(os.path.join(ROOT, rel), encoding="utf-8") as f:
            lines = f.read().lower().splitlines()
        for line in lines:
            for word in ("faster_whisper", "whispermodel", "--prepare-offline-model", "offlinemodelpath =>"):
                assert word not in line, f"{rel} still has {word}: {line.strip()}"
            # The installer may only name the package to REMOVE what older versions installed.
            assert "faster-whisper" not in line or "uninstall" in line, f"{rel}: {line.strip()}"


def test_old_app_arguments_are_accepted():
    argv = sys.argv
    calls = []
    real = lt.run_windows_captions
    try:
        with tempfile.TemporaryDirectory() as tmp:
            sys.argv = ["live_transcriber.py", "--wav", os.path.join(tmp, "call.wav"), "--engine", "auto",
                        "--model", os.path.join(tmp, "whisper-base"), "--locale", "en-US"]
            lt.run_windows_captions = lambda args, out, stop: calls.append(args.locale) or 0
            assert lt.main() == 0
            assert calls == ["en-US"], "the Windows engine must be used whatever --engine says"
    finally:
        sys.argv, lt.run_windows_captions = argv, real


if __name__ == "__main__":
    for name, fn in list(globals().items()):
        if name.startswith("test_"):
            fn()
            print("ok", name)
    print("PASS")
