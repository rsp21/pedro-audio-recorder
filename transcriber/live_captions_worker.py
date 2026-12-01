"""Stream Windows Live Captions backend events without opening its window."""

import argparse
import ctypes as ct
from ctypes import wintypes as wt
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import threading
import time
import uuid

# This Windows component has no public SDK contract. Verify the binary before
# calling the interface slots identified from its matching Microsoft symbols.
BACKEND_SHA256 = "73a90cc1c7f5ac8035e87ce82af250a11d1603aa36b5c35814755eeb465836bf"
BACKEND_NAME = "LiveCaptionsBackend.CaptionBackend"
SWITCH_MODEL_LOCALE = 29
GET_MODEL_LOCALE = 31
IS_MODEL_AVAILABLE = 21
GET_MICROPHONE = 32
SET_MICROPHONE = 33
START = 6
STOP = 7
ADD_CAPTION = 10
REMOVE_CAPTION = 11
ADD_ERROR = 12
REMOVE_ERROR = 13
GET_TEXT = 6
GET_IS_FINAL = 7
ACTIVATE_INSTANCE = 6
RELEASE = 2
# Private C++ ABI for the verified backend binary above. The configuration is
# kept opaque and passed back to the in-process speech SDK.
GET_SPEECH_CONFIG_RVA = 0x2E848
RELEASE_SHARED_CONFIG_RVA = 0x5B10
CAPTION_INTERFACE_OFFSET = 8
EMBEDDED_CONFIG_HANDLE_OFFSET = 16
DLL_SEARCH_FLAGS = 0x1500  # DLL directory, configured directories and System32.
MODEL_NAMES = {
    "en-US": "Windows English (US) V10",
    "es-MX": "Windows Spanish (Mexico)",
    "zh-CN": "Windows Chinese (Simplified, Mainland China)",
}
PACK_PATH = re.compile(rb"MicrosoftWindows\.Speech\.([a-z]{2}-[a-z]{2})\.1_[\d.]+_x64__cw5n1h2txyewy\\sr\.ini", re.I)

P = ct.c_void_p
HRESULT = ct.c_int32
TOKEN = ct.c_int64
WIN = ct.WINFUNCTYPE
OUTPUT_LOCK = threading.Lock()

def emit(kind, **fields):
    with OUTPUT_LOCK:
        print(json.dumps({"type": kind, **fields}, ensure_ascii=True), flush=True)

def api(dll, name, result, *args):
    function = getattr(dll, name)
    function.restype = result
    function.argtypes = args
    return function

def method(instance, index, result, *args):
    table = ct.cast(instance, ct.POINTER(ct.POINTER(P)))[0]
    return WIN(result, P, *args)(table[index])

def check(result, operation):
    if result < 0:
        raise RuntimeError(f"{operation} failed (0x{result & 0xffffffff:08X}).")

def appx_query(command):
    windows = Path(os.environ["SystemRoot"])
    powershell = windows / "System32" / "WindowsPowerShell" / "v1.0" / "powershell.exe"
    result = subprocess.run(
        [str(powershell), "-NoProfile", "-NonInteractive", "-Command", command],
        capture_output=True, text=True, timeout=15, check=True,
        creationflags=subprocess.CREATE_NO_WINDOW,
    )
    return result.stdout.strip()


def find_vclibs():
    location = appx_query("(Get-AppxPackage -Name Microsoft.VCLibs.140.00 | Where-Object Architecture -eq X64).InstallLocation")
    if not location or not Path(location).is_dir():
        raise RuntimeError("The installed x64 Microsoft.VCLibs.140.00 package was not found.")
    return location


def verified_backend_file():
    path = (Path(os.environ["SystemRoot"]) / "SystemApps"
            / "MicrosoftWindows.Client.Core_cw5n1h2txyewy" / "LiveCaptionsBackendDll.dll")
    if sys.platform != "win32" or ct.sizeof(P) != 8 or not path.is_file() or hashlib.sha256(path.read_bytes()).hexdigest() != BACKEND_SHA256:
        raise RuntimeError("This Windows caption backend build has not been verified for direct capture.")
    return path


def check_english_v10():
    directory = appx_query(
        "(Get-AppxPackage -Name MicrosoftWindows.Speech.en-US.1 | "
        "Where-Object Architecture -eq X64 | Sort-Object Version -Descending | Select-Object -First 1).InstallLocation"
    )
    if directory:
        config = Path(directory) / "lp.config"
        if config.is_file() and re.search(r"(?im)^name\s*=\s*Microsoft Speech Recognizer en-US FP Model V10\s*$",
                                          config.read_text(encoding="utf-8-sig")):
            return
    raise RuntimeError("The Windows English (US) V10 speech pack is not available to this Windows user.")

class Delegate:
    """An agile WinRT event sink. The Python callbacks execute under the GIL."""

    _interfaces = {
        uuid.UUID("00000000-0000-0000-c000-000000000046").bytes_le,
        uuid.UUID("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90").bytes_le,
    }

    def __init__(self, argument_type, callback):
        self._references = 1
        self._callback = callback
        self._methods = (
            WIN(HRESULT, P, P, ct.POINTER(P))(self._query),
            WIN(wt.ULONG, P)(self._add_ref),
            WIN(wt.ULONG, P)(self._release),
            WIN(HRESULT, P, P, argument_type)(self._invoke),
        )
        self._table = (P * len(self._methods))(*(ct.cast(fn, P) for fn in self._methods))
        self._object = (P * 1)(ct.cast(self._table, P))
        self.pointer = ct.cast(self._object, P)

    def _query(self, this, iid, out):
        if ct.string_at(iid, 16) in self._interfaces:
            out[0] = self.pointer
            self._add_ref(this)
            return 0
        out[0] = None
        return -2147467262  # E_NOINTERFACE

    def _add_ref(self, this):
        self._references += 1
        return self._references

    def _release(self, this):
        self._references -= 1
        return self._references

    def _invoke(self, this, sender, argument):
        try:
            self._callback(argument)
        except Exception as error:
            emit("error", message=str(error))
            return -2147467259  # E_FAIL
        return 0

class CaptionBackend:
    def __init__(self, stop, emit_event=emit, include_mic=False, locale="en-US"):
        self.stop = stop
        self.emit = emit_event
        self.include_mic = include_mic
        if locale not in MODEL_NAMES:
            raise ValueError(f"Unsupported Windows speech language: {locale}")
        self.locale = locale
        self.error = None
        self.pack = None
        self.started = 0
        self.segments = []
        self.last_partial = ""
        self.last_end = 0.0
        self.instance = P()
        self.factory = P()
        self.name = P()
        self.handlers = []
        self.running = False
        self.initialized = False
        self.directories = []
        self.log_callback = None
        self.set_log_callback = None

    def open(self, *, capture=True):
        backend_file = verified_backend_file()
        runtime = backend_file.parent / "LiveCaptions"
        self.directories.append(os.add_dll_directory(str(runtime)))
        self.directories.append(os.add_dll_directory(find_vclibs()))
        set_search = api(ct.windll.kernel32, "SetDefaultDllDirectories", wt.BOOL, wt.DWORD)
        if not set_search(0x1400):
            raise ct.WinError()
        libraries = {}
        for suffix in ("core", "extension.onnxruntime", "extension.embedded.sr.runtime",
                       "extension.embedded.sr", "extension.lu", "extension.audio.sys", "extension.telemetry"):
            libraries[suffix] = ct.WinDLL(str(runtime / f"Microsoft.CognitiveServices.Speech.{suffix}.dll"),
                                          winmode=DLL_SEARCH_FLAGS)
        self.backend = ct.WinDLL(str(backend_file), winmode=DLL_SEARCH_FLAGS)
        self.core = libraries["core"]
        self.com = ct.WinDLL("combase")
        check(api(self.com, "RoInitialize", HRESULT, wt.DWORD)(1), "Initialize Windows Runtime")
        self.initialized = True
        self.create_string = api(self.com, "WindowsCreateString", HRESULT, wt.LPCWSTR, wt.UINT, ct.POINTER(P))
        self.delete_string = api(self.com, "WindowsDeleteString", HRESULT, P)
        self.raw_string = api(self.com, "WindowsGetStringRawBuffer", P, P, ct.POINTER(wt.UINT))
        check(self.create_string(BACKEND_NAME, len(BACKEND_NAME), ct.byref(self.name)), "Create backend class name")
        factory = api(self.backend, "DllGetActivationFactory", HRESULT, P, ct.POINTER(P))
        check(factory(self.name, ct.byref(self.factory)), "Load caption backend factory")
        check(method(self.factory, ACTIVATE_INSTANCE, HRESULT, ct.POINTER(P))(
            self.factory, ct.byref(self.instance)), "Create caption backend")

        self.log_callback = ct.CFUNCTYPE(None, ct.c_char_p)(self._log_line)
        self.set_log_callback = api(self.core, "diagnostics_logmessage_set_callback", HRESULT, P)
        check(self.set_log_callback(ct.cast(self.log_callback, P)), "Observe selected speech pack")

        language = P()
        check(self.create_string(self.locale, len(self.locale), ct.byref(language)), "Create caption language")
        try:
            # Set the locale on this backend instance before starting recognition.
            check(method(self.instance, SWITCH_MODEL_LOCALE, HRESULT, P, ct.c_bool)(
                self.instance, language, True), "Select caption language")
        finally:
            self.delete_string(language)
        if self._read_string(self.instance, GET_MODEL_LOCALE).casefold() != self.locale.casefold():
            raise RuntimeError(f"Windows could not select {MODEL_NAMES[self.locale]}.")
        available = ct.c_bool()
        check(method(self.instance, IS_MODEL_AVAILABLE, HRESULT, ct.POINTER(ct.c_bool))(
            self.instance, ct.byref(available)), "Check caption language pack")
        if not available.value:
            raise RuntimeError(f"Install the {MODEL_NAMES[self.locale]} speech pack before recording.")
        if not capture:
            return
        check(method(self.instance, SET_MICROPHONE, HRESULT, ct.c_bool)(
            self.instance, self.include_mic), "Configure Windows microphone input")
        enabled = ct.c_bool()
        check(method(self.instance, GET_MICROPHONE, HRESULT, ct.POINTER(ct.c_bool))(
            self.instance, ct.byref(enabled)), "Verify Windows microphone input")
        if enabled.value != self.include_mic:
            raise RuntimeError("The Windows caption backend did not apply the microphone setting.")
        self._subscribe(ADD_CAPTION, REMOVE_CAPTION, Delegate(P, self._caption))
        self._subscribe(ADD_ERROR, REMOVE_ERROR, Delegate(ct.c_int32, self._backend_error))
        self.started = time.monotonic()
        check(method(self.instance, START, HRESULT)(self.instance), "Start caption backend")
        self.running = True

    def open_stream_recognizer(self, emit_event):
        recognizer = StreamRecognizer(self, emit_event)
        try:
            recognizer.open()
        except BaseException:
            recognizer.close()
            raise
        return recognizer

    def _subscribe(self, add, remove, handler):
        token = TOKEN()
        check(method(self.instance, add, HRESULT, P, ct.POINTER(TOKEN))(
            self.instance, handler.pointer, ct.byref(token)), "Subscribe to caption backend")
        self.handlers.append((remove, token, handler))

    def _read_string(self, instance, index):
        handle = P()
        check(method(instance, index, HRESULT, ct.POINTER(P))(instance, ct.byref(handle)), "Read backend text")
        try:
            length = wt.UINT()
            address = self.raw_string(handle, ct.byref(length))
            return ct.wstring_at(address, length.value) if address else ""
        finally:
            if handle:
                self.delete_string(handle)

    def _log_line(self, line):
        match = PACK_PATH.search(line or b"")
        if match and self.pack is None and match.group(1).decode("ascii").casefold() == self.locale.casefold():
            self.pack = match.group().decode("ascii")
            self.emit("model", package=self.pack, language=self.locale)

    def _backend_error(self, code):
        self.error = f"Windows caption backend reported error {code}."
        self.stop.set()

    def _caption(self, argument):
        if self.pack is None:
            return
        text = self._read_string(argument, GET_TEXT).strip()
        final = ct.c_bool()
        check(method(argument, GET_IS_FINAL, HRESULT, ct.POINTER(ct.c_bool))(
            argument, ct.byref(final)), "Read caption result state")
        if final.value and text:
            end = round(time.monotonic() - self.started, 3)
            segment = {"text": text, "start": self.last_end, "end": end, "speaker": None}
            self.last_end = end
            self.segments.append(segment)
            self.last_partial = ""
            self.emit("segment", **segment)
        elif text != self.last_partial:
            self.last_partial = text
            self.emit("partial", text=text)

    def close(self):
        if self.running:
            method(self.instance, STOP, HRESULT)(self.instance)
        for remove, token, _ in reversed(self.handlers):
            method(self.instance, remove, HRESULT, TOKEN)(self.instance, token)
        for value in (self.instance, self.factory):
            if value:
                method(value, RELEASE, wt.ULONG)(value)
        if self.set_log_callback is not None:
            self.set_log_callback(None)
        if self.name:
            self.delete_string(self.name)
        if self.initialized:
            self.com.RoUninitialize()
        for directory in reversed(self.directories):
            directory.close()


class StreamRecognizer:
    """Recognizes a single 16 kHz PCM stream using the selected speech pack."""

    _callback_type = ct.CFUNCTYPE(None, P, P, P)

    def __init__(self, backend, emit_event):
        self.backend_module = backend.backend._handle
        self.backend_instance = backend.instance.value
        self.core = backend.core
        self.emit = emit_event
        self.config = (P * 2)()
        self.recognizer, self.audio_config, self.stream, self.format = P(), P(), P(), P()
        self.callbacks = []
        self.stopped = threading.Event()
        self.running = False
        self.finished = False
        self.error = None

    def _call(self, name, types, *args):
        code = api(self.core, name, ct.c_uint64, *types)(*args)
        if code:
            raise RuntimeError(f"{name} failed (0x{code:X}).")

    def _subscribe(self, name, callback):
        c_callback = self._callback_type(callback)
        self.callbacks.append(c_callback)
        self._call(name, (P, self._callback_type, P), self.recognizer, c_callback, None)

    def open(self):
        get_config = WIN(P, P, ct.POINTER(P))(self.backend_module + GET_SPEECH_CONFIG_RVA)
        get_config(self.backend_instance - CAPTION_INTERFACE_OFFSET, self.config)
        if not self.config[0] or not self.config[1]:
            raise RuntimeError("Windows did not create the speech configuration.")
        config = P.from_address(self.config[0] + EMBEDDED_CONFIG_HANDLE_OFFSET)
        if not config.value:
            raise RuntimeError("The Windows speech configuration has no recognition handle.")

        out_handle = ct.POINTER(P)
        self._call("audio_stream_format_create_from_waveformat_pcm",
                   (out_handle, ct.c_uint32, ct.c_uint8, ct.c_uint8), ct.byref(self.format), 16000, 16, 1)
        self._call("audio_stream_create_push_audio_input_stream", (out_handle, P),
                   ct.byref(self.stream), self.format)
        self._call("audio_config_create_audio_input_from_stream", (out_handle, P),
                   ct.byref(self.audio_config), self.stream)
        self._call("recognizer_create_speech_recognizer_from_config", (out_handle, P, P),
                   ct.byref(self.recognizer), config, self.audio_config)
        self._subscribe("recognizer_recognizing_set_callback", self._on_partial)
        self._subscribe("recognizer_recognized_set_callback", self._on_final)
        self._subscribe("recognizer_session_stopped_set_callback", self._on_stopped)
        self._subscribe("recognizer_canceled_set_callback", self._on_canceled)
        self._call("recognizer_start_continuous_recognition", (P,), self.recognizer)
        self.running = True

    def write(self, pcm):
        if pcm and not self.finished:
            self._call("push_audio_input_stream_write", (P, ct.c_char_p, ct.c_uint32),
                       self.stream, pcm, len(pcm))

    def finish(self):
        if self.running and not self.finished:
            self.finished = True
            self._call("push_audio_input_stream_close", (P,), self.stream)

    def _release(self, name, handle):
        if handle:
            api(self.core, name, ct.c_uint64, P)(handle)

    def _on_result(self, event, final):
        result = P()
        try:
            self._call("recognizer_recognition_event_get_result", (P, ct.POINTER(P)),
                       event, ct.byref(result))
            reason = ct.c_int()
            self._call("result_get_reason", (P, ct.POINTER(ct.c_int)), result, ct.byref(reason))
            if reason.value != (3 if final else 2):  # RecognizedSpeech / RecognizingSpeech
                return
            text = ct.create_string_buffer(32768)
            self._call("result_get_text", (P, ct.c_char_p, ct.c_uint32), result, text, len(text))
            offset, duration = ct.c_uint64(), ct.c_uint64()
            for name, value in (("result_get_offset", offset), ("result_get_duration", duration)):
                self._call(name, (P, ct.POINTER(ct.c_uint64)), result, ct.byref(value))
            start = offset.value / 10_000_000
            end = start + duration.value / 10_000_000
            self.emit("segment" if final else "partial", text=text.value.decode("utf-8"), start=start, end=end)
        except Exception as exc:
            self.error = str(exc)
        finally:
            self._release("recognizer_result_handle_release", result)
            self._release("recognizer_event_handle_release", event)

    def _on_partial(self, recognizer, event, context):
        self._on_result(event, False)

    def _on_final(self, recognizer, event, context):
        self._on_result(event, True)

    def _on_stopped(self, recognizer, event, context):
        self._release("recognizer_event_handle_release", event)
        self.stopped.set()

    def _on_canceled(self, recognizer, event, context):
        result = P()
        try:
            self._call("recognizer_recognition_event_get_result", (P, ct.POINTER(P)),
                       event, ct.byref(result))
            reason = ct.c_int()
            self._call("result_get_reason_canceled", (P, ct.POINTER(ct.c_int)), result, ct.byref(reason))
            if reason.value == 1:  # CancellationReason_Error
                error_code = ct.c_int()
                self._call("result_get_canceled_error_code", (P, ct.POINTER(ct.c_int)),
                           result, ct.byref(error_code))
                self.error = f"Windows canceled recognition (error {error_code.value})."
        except Exception as exc:
            self.error = str(exc)
        finally:
            self._release("recognizer_result_handle_release", result)
            self._release("recognizer_event_handle_release", event)

    def close(self):
        try:
            if self.running and not self.stopped.is_set():
                self._call("recognizer_stop_continuous_recognition", (P,), self.recognizer)
        finally:
            self._release("recognizer_handle_release", self.recognizer)
            self._release("audio_config_release", self.audio_config)
            self._release("audio_stream_release", self.stream)
            self._release("audio_stream_format_release", self.format)
            if self.config[1]:
                WIN(None, P)(self.backend_module + RELEASE_SHARED_CONFIG_RVA)(self.config[1])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check-backend", action="store_true", help="Verify that this Windows backend build is supported.")
    parser.add_argument("--check-model", action="store_true", help="Check the installed speech model without capturing audio.")
    parser.add_argument("--stdin-stop", action="store_true", help="Stop when stdin receives a line or closes.")
    parser.add_argument("--include-mic", action="store_true", help="Include the default Windows input device.")
    parser.add_argument("--locale", choices=MODEL_NAMES, default="en-US")
    parser.add_argument("--test-wav", type=Path, help="Play a reference WAV through the default sound output.")
    args = parser.parse_args()
    if args.check_backend or args.check_model:
        try:
            verified_backend_file()
            if args.check_model:
                if args.locale == "en-US":
                    check_english_v10()
                backend = CaptionBackend(threading.Event(), locale=args.locale)
                try:
                    backend.open(capture=False)
                    stream = backend.open_stream_recognizer(lambda *_args, **_fields: None)
                    try:
                        stream.write(bytes(32000))
                        stream.finish()
                        if not stream.stopped.wait(8) or stream.error or not backend.pack:
                            raise RuntimeError(stream.error or "Windows did not verify the requested speech pack.")
                    finally:
                        stream.close()
                finally:
                    backend.close()
        except Exception as exc:
            emit("error", message=str(exc))
            return 1
        return 0

    stop = threading.Event()
    if args.stdin_stop:
        def wait_for_stop():
            sys.stdin.readline()
            stop.set()
        threading.Thread(target=wait_for_stop, daemon=True).start()

    backend = CaptionBackend(stop, include_mic=args.include_mic, locale=args.locale)
    try:
        backend.open()
        emit("status", message="Listening to PC audio and microphone…" if args.include_mic else "Listening to system audio…")
        if args.test_wav is not None:
            import winsound
            if not stop.wait(1.5):
                winsound.PlaySound(str(args.test_wav), winsound.SND_FILENAME | winsound.SND_NODEFAULT)
                stop.wait(2.5)
        else:
            while not stop.wait(0.25):
                pass
    except KeyboardInterrupt:
        pass
    except (OSError, RuntimeError, subprocess.SubprocessError) as error:
        emit("error", message=str(error))
        return 1
    finally:
        backend.close()

    if backend.error or backend.pack is None:
        emit("error", message=backend.error or f"Windows did not confirm loading the {MODEL_NAMES[args.locale]} speech pack.")
        return 1
    emit("done", segments=backend.segments, diarized=False)
    return 0

if __name__ == "__main__":
    sys.exit(main())

