"""RSP Audio Recorder - live transcription worker.

Follows the audio that pedro-audio-recorder-core.exe is writing and transcribes
it with Windows speech recognition (the Live Captions backend, see
live_captions_worker.py) while the recording is still running. The core writes
<name>.sources.wav (16 kHz, left = PC audio, right = microphone) next to the
mixed <name>.wav; each channel goes to its own recognizer so every line is
labelled with where it came from.

Windows speech recognition is the only engine. English needs the Windows
English (US) V10 speech pack for the signed-in user; without it the recording
gets an error line and no transcript. There is no offline fallback: Whisper was
removed on 2026-12-01 and must not come back.

Started by the recorder app for every recording:

    python live_transcriber.py --wav "C:\\...\\audio-20261119-101500.wav"
                               --stop-event "Local\\RSPAudioStop_1234"
                               --parent-pid 1234

Output, next to the WAV (this is the transcript history the viewer reads):

  <name>.transcript.jsonl   append-only, one JSON object per line
      {"type": "meta", "audio": str, "started": iso8601}
      {"type": "model", "model": str, "device": "windows", "package": str, "source": "pc" | "mic"}
      {"type": "language", "language": "en-US" | "es-MX" | "zh-CN", "probability": 1.0, "source": "pc" | "mic"}
      {"type": "segment", "start": 12.3, "end": 15.9, "text": "...", "source": "pc" | "mic"}
      {"type": "done", "duration": 431.2}
      {"type": "error", "message": "..."}

  <name>.live.json          rewritten ~once per second while recording, deleted at the end
      {"status": "loading" | "listening" | "finishing" | "error",
       "message": str, "partials": {"pc": str, "mic": str}, "partialStarts": {"pc": float, "mic": float},
       "position": float, "updated": epoch}
"""

from __future__ import annotations

import argparse
import ctypes
import json
import os
import sys
from threading import Event
import time
import traceback
from datetime import datetime, timezone

import numpy as np

SR = 16000                 # sample rate of the recorder's sources file

DEBUG = os.environ.get("RSP_TRANSCRIBER_DEBUG") == "1"
LOG_DIR = os.path.join(os.environ.get("LOCALAPPDATA", "."), "RSP-Audio-Recorder")


def log(msg: str) -> None:
    line = f"{datetime.now():%Y-%m-%d %H:%M:%S} {msg}"
    try:
        sys.stderr.write(line + "\n")
        sys.stderr.flush()
    except Exception:
        pass
    try:
        os.makedirs(LOG_DIR, exist_ok=True)
        with open(os.path.join(LOG_DIR, "transcriber.log"), "a", encoding="utf-8") as f:
            f.write(line + "\n")
    except Exception:
        pass


# --------------------------------------------------------------------------- #
# Windows helpers
# --------------------------------------------------------------------------- #

SYNCHRONIZE = 0x00100000
_k32 = ctypes.WinDLL("kernel32", use_last_error=True) if os.name == "nt" else None


def open_event(name: str | None):
    if not name or not _k32:
        return None
    _k32.OpenEventW.restype = ctypes.c_void_p
    h = _k32.OpenEventW(SYNCHRONIZE, False, name)
    return h or None


def is_signaled(handle) -> bool:
    return bool(handle) and _k32.WaitForSingleObject(ctypes.c_void_p(handle), 0) == 0


def process_alive(pid: int | None) -> bool:
    if not pid or not _k32:
        return True
    _k32.OpenProcess.restype = ctypes.c_void_p
    h = _k32.OpenProcess(SYNCHRONIZE, False, pid)
    if not h:
        return False
    try:
        return _k32.WaitForSingleObject(ctypes.c_void_p(h), 0) != 0  # WAIT_TIMEOUT = still running
    finally:
        _k32.CloseHandle(ctypes.c_void_p(h))


# --------------------------------------------------------------------------- #
# Growing WAV reader (48 kHz stereo PCM16 from the recorder core -> 16 kHz mono)
# --------------------------------------------------------------------------- #

class WavTail:
    def __init__(self, path: str):
        self.path = path
        self.f = None
        self.rate = 48000
        self.channels = 2
        self.data_offset = 44
        self.pos = 0  # bytes of PCM consumed
        self.carry = b""
        self.taps = None
        self.hist = np.zeros(0, dtype=np.float32)
        self.phase = 0

    def _open(self) -> bool:
        if self.f:
            return True
        try:
            f = open(self.path, "rb")
        except OSError:
            return False
        head = f.read(44)
        if len(head) < 44 or head[:4] != b"RIFF" or head[8:12] != b"WAVE":
            f.close()
            return False
        self.channels = int.from_bytes(head[22:24], "little") or 2
        self.rate = int.from_bytes(head[24:28], "little") or 48000
        self.f = f
        self._design_filter()
        log(f"wav opened rate={self.rate} channels={self.channels}")
        return True

    def _design_filter(self) -> None:
        # Windowed-sinc low-pass at ~7.2 kHz before decimating to 16 kHz.
        self.step = self.rate / SR
        cutoff = 0.45 * SR / self.rate
        n = np.arange(-32, 33)
        taps = 2 * cutoff * np.sinc(2 * cutoff * n) * np.hamming(len(n))
        self.taps = (taps / taps.sum()).astype(np.float32)
        self.hist = np.zeros(len(self.taps) - 1, dtype=np.float32)

    def read(self) -> np.ndarray:
        """Newly written audio at 16 kHz, shape (samples, channels); possibly empty.

        16 kHz files (the sources file) are returned channel by channel; anything
        else (the mixed 48 kHz WAV) is mixed to mono and resampled: shape (n, 1).
        """
        empty = np.zeros((0, self.channels if self.rate == SR else 1), dtype=np.float32)
        if not self._open():
            return np.zeros((0, 1), dtype=np.float32)
        self.f.seek(self.data_offset + self.pos)
        new = self.f.read()
        if not new:
            return empty
        self.pos += len(new)
        raw = self.carry + new
        frame = 2 * self.channels
        usable = len(raw) // frame * frame
        self.carry = raw[usable:]
        pcm = np.frombuffer(raw[:usable], dtype=np.int16).reshape(-1, self.channels).astype(np.float32) / 32768.0
        if self.rate == SR:
            return pcm
        mono = pcm.mean(axis=1)
        # Filter with history so chunk boundaries are seamless.
        x = np.concatenate([self.hist, mono])
        y = np.convolve(x, self.taps, mode="valid")
        self.hist = x[-(len(self.taps) - 1):]
        if abs(self.step - round(self.step)) < 1e-6:
            k = int(round(self.step))
            out = y[self.phase::k]
            self.phase = (self.phase - len(y)) % k
        else:  # non-integer ratio (e.g. 44.1 kHz): linear interpolation
            idx = np.arange(self.phase, len(y) - 1, self.step)
            out = np.interp(idx, np.arange(len(y)), y).astype(np.float32)
            self.phase = (idx[-1] + self.step - len(y)) if len(idx) else self.phase - len(y)
        return out.astype(np.float32).reshape(-1, 1)

    def close(self) -> None:
        if self.f:
            self.f.close()
            self.f = None


# --------------------------------------------------------------------------- #
# Transcript writer
# --------------------------------------------------------------------------- #

class Output:
    def __init__(self, wav: str):
        stem = os.path.splitext(wav)[0]
        self.jsonl = stem + ".transcript.jsonl"
        self.live = stem + ".live.json"
        self.status = "loading"
        self.message = "Loading speech modelΓÇª"
        self.partials: dict[str, str] = {}
        self.partial_starts: dict[str, float] = {}   # session time where each pending line begins
        self.position = 0.0

    def append(self, **obj) -> None:
        with open(self.jsonl, "a", encoding="utf-8") as f:
            f.write(json.dumps(obj, ensure_ascii=False) + "\n")

    def publish(self, **changes) -> None:
        for k, v in changes.items():
            setattr(self, k, v)
        data = {"status": self.status, "message": self.message, "partials": self.partials,
                "partialStarts": self.partial_starts,
                "position": round(self.position, 2), "updated": time.time()}
        tmp = self.live + ".tmp"
        try:
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(data, f, ensure_ascii=False)
            os.replace(tmp, self.live)
        except OSError as exc:  # viewer may be reading it; next tick retries
            log(f"live.json write skipped: {exc}")

    def set_partial(self, source: str | None, text: str, start: float | None = None) -> None:
        self.partials[source or "mixed"] = text
        if text and start is not None:
            self.partial_starts[source or "mixed"] = round(start, 2)
        else:
            self.partial_starts.pop(source or "mixed", None)

    def finish(self) -> None:
        try:
            os.remove(self.live)
        except OSError:
            pass


def run_windows_captions(args, out: Output, stop) -> int:
    # The app launches Python in isolated mode, so resolve the trusted sibling explicitly.
    from importlib.util import module_from_spec, spec_from_file_location
    from pathlib import Path
    from queue import Empty, SimpleQueue

    spec = spec_from_file_location("live_captions_worker", Path(__file__).with_name("live_captions_worker.py"))
    backend_module = module_from_spec(spec)
    spec.loader.exec_module(backend_module)
    model_name = backend_module.MODEL_NAMES[args.locale]

    pause = open_event(args.pause_event)
    if (args.stop_event and not stop) or (args.pause_event and not pause):
        raise RuntimeError("Could not open the Windows caption recording controls.")

    events = SimpleQueue()
    backend = backend_module.CaptionBackend(Event(), locale=args.locale)
    tail = WavTail(os.path.splitext(args.wav)[0] + ".sources.wav")
    streams = {}
    mic_failure = False
    frames = 0

    def enqueue(source, kind, **fields):
        events.put((source, kind, fields))

    def apply_events():
        while True:
            try:
                source, kind, event = events.get_nowait()
            except Empty:
                return
            if kind == "partial":
                out.set_partial(source, event["text"], event["start"])
            elif kind == "segment" and event["text"]:
                out.append(type="segment", start=round(event["start"], 2), end=round(event["end"], 2),
                           text=event["text"], source=source)
                out.set_partial(source, "")

    def report_mic_error(error):
        nonlocal mic_failure
        mic_failure = True
        message = f"Microphone transcription failed: {error}"
        log(message)
        out.append(type="error", message=message)

    def read_sources():
        nonlocal frames
        if not tail._open():
            return
        if tail.rate != SR or tail.channels != 2:
            raise RuntimeError("The recorder did not provide a 16 kHz stereo source file.")
        tracks = tail.read()
        frames += len(tracks)
        # The recorder writes both channels against the same sample clock, including silence.
        # This keeps PC and microphone offsets comparable through pauses and delayed captions.
        for source, channel in (("pc", 0), ("mic", 1)):
            stream = streams.get(source)
            if stream is None or (source == "mic" and mic_failure):
                continue
            try:
                if stream.error:
                    raise RuntimeError(stream.error)
                if len(tracks):
                    stream.write(np.rint(tracks[:, channel] * 32768).astype("<i2").tobytes())
            except Exception as exc:
                if source == "pc":
                    raise
                report_mic_error(exc)

    verified_model = False

    def verify_model():
        nonlocal verified_model
        if backend.pack and not verified_model:
            for source in streams:
                out.append(type="model", model=model_name, device="windows",
                           package=backend.pack, source=source)
                out.append(type="language", language=args.locale, probability=1.0, source=source)
            verified_model = True

    try:
        out.publish(status="loading", message=f"Loading {model_name} speech pack")
        backend_module.verified_backend_file()
        if args.locale == "en-US":
            backend_module.check_english_v10()
        backend.open(capture=False)
        streams["pc"] = backend.open_stream_recognizer(lambda kind, **event: enqueue("pc", kind, **event))
        if args.include_mic:
            try:
                streams["mic"] = backend.open_stream_recognizer(lambda kind, **event: enqueue("mic", kind, **event))
            except Exception as exc:
                report_mic_error(exc)

        started = time.monotonic()
        while not is_signaled(stop) and process_alive(args.parent_pid):
            read_sources()
            if not tail.f and time.monotonic() - started > 5:
                raise RuntimeError("The recorder did not provide the separate audio tracks.")
            verify_model()
            if not verified_model and time.monotonic() - started > 15:
                raise RuntimeError(f"Windows did not confirm loading the {model_name} speech pack.")
            if verified_model:
                apply_events()
            if mic_failure:
                out.set_partial("mic", "")
            if verified_model and tail.f:
                if is_signaled(pause):
                    listening = "Paused"
                elif mic_failure:
                    listening = "Listening to system audio. Microphone transcription unavailable."
                elif args.include_mic:
                    listening = "Listening to PC audio and microphone"
                else:
                    listening = "Listening to system audio"
                out.publish(status="listening", message=listening, position=frames / SR)
            time.sleep(0.15)

        out.publish(status="finishing", message="Finishing transcript")
        time.sleep(0.6)  # Allow the core to finish writing the sources file.
        read_sources()
        for stream in streams.values():
            stream.finish()
        for source, stream in streams.items():
            if source == "mic" and mic_failure:
                continue
            try:
                if not stream.stopped.wait(8):
                    raise RuntimeError("The Windows recognizer did not finish.")
                if stream.error:
                    raise RuntimeError(stream.error)
            except Exception as exc:
                if source == "pc":
                    raise
                report_mic_error(exc)
        verify_model()
        if verified_model:
            apply_events()
    finally:
        try:
            try:
                for stream in streams.values():
                    stream.close()
            finally:
                backend.close()
        finally:
            tail.close()
            if pause:
                _k32.CloseHandle(ctypes.c_void_p(pause))
    out.append(type="done", duration=round(frames / SR, 2))
    return 0


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--wav", required=True)
    ap.add_argument("--stop-event")
    ap.add_argument("--pause-event")
    ap.add_argument("--include-mic", action="store_true")
    ap.add_argument("--locale", choices=("en-US", "es-MX", "zh-CN"), default="en-US")
    ap.add_argument("--parent-pid", type=int)
    # Windows speech recognition is the only engine. "auto" and --model are accepted and ignored so an
    # app build from before 2026-12-01 (which could pass them) still starts this worker.
    ap.add_argument("--engine", choices=("windows-live-captions", "auto"), default="windows-live-captions")
    ap.add_argument("--model", help=argparse.SUPPRESS)
    args = ap.parse_args()

    out = Output(args.wav)
    out.publish()
    # Written first so the viewer lists the recording while the speech pack loads.
    out.append(type="meta", audio=os.path.basename(args.wav),
               started=datetime.now(timezone.utc).astimezone().isoformat(timespec="seconds"))
    log(f"start wav={args.wav}")
    stop = open_event(args.stop_event)

    try:
        return run_windows_captions(args, out, stop)
    except Exception as exc:
        log("ERROR " + traceback.format_exc())
        out.append(type="error", message=str(exc))
        out.append(type="done", duration=out.position)
        out.publish(status="error", message=str(exc))
        time.sleep(2)
        return 1
    finally:
        out.finish()
        if stop:
            _k32.CloseHandle(ctypes.c_void_p(stop))


if __name__ == "__main__":
    sys.exit(main())
