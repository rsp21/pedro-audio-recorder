using System.Runtime.InteropServices;

namespace RSPAudioRecorder;

internal sealed unsafe class WindowsSpeechStream(WindowsSpeechBackend backend,
    Action<bool, string, double, double> onResult, bool shorterTurns = false) : IDisposable
{
    public const int SampleRate = 16000;
    private readonly ManualResetEventSlim _stopped = new();
    private readonly List<SpeechCallback> _callbacks = [];
    private nint _sharedConfig, _recognizer, _audioConfig, _stream, _format;
    private bool _running, _finished;
    private string? _error;

    public void Open()
    {
        nint config = backend.GetConfig(out _sharedConfig);
        if (shorterTurns) ConfigureForSpeakerTurns(config);
        nint handle = 0;
        ulong result = ((delegate* unmanaged<nint*, uint, byte, byte, ulong>)
            backend.Export("audio_stream_format_create_from_waveformat_pcm"))(&handle, SampleRate, 16, 1);
        _format = handle;
        Check(result, "Create PCM format");
        _stream = Create("audio_stream_create_push_audio_input_stream", _format);
        _audioConfig = Create("audio_config_create_audio_input_from_stream", _stream);
        handle = 0;
        result = ((delegate* unmanaged<nint*, nint, nint, ulong>)
            backend.Export("recognizer_create_speech_recognizer_from_config"))(&handle, config, _audioConfig);
        _recognizer = handle;
        Check(result, "Create speech recognizer");

        Subscribe("recognizer_recognizing_set_callback", (_, evt, _) => ReadResult(evt, false));
        Subscribe("recognizer_recognized_set_callback", (_, evt, _) => ReadResult(evt, true));
        Subscribe("recognizer_canceled_set_callback", (_, evt, _) => ReadCancellation(evt));
        Subscribe("recognizer_session_stopped_set_callback", (_, evt, _) =>
        {
            Release("recognizer_event_handle_release", evt);
            _stopped.Set();
        });
        Check(Call("recognizer_start_continuous_recognition", _recognizer), "Start speech recognition");
        _running = true;
    }

    public void Write(ReadOnlySpan<byte> pcm)
    {
        CheckError();
        if (pcm.IsEmpty) return;
        fixed (byte* input = pcm)
        {
            ulong code = ((delegate* unmanaged<nint, byte*, uint, ulong>)
                backend.Export("push_audio_input_stream_write"))(_stream, input, (uint)pcm.Length);
            Check(code, "Submit audio");
        }
    }

    public void Finish()
    {
        if (!_running || _finished) return;
        _finished = true;
        Check(Call("push_audio_input_stream_close", _stream), "Finish audio stream");
    }

    public void WaitForCompletion()
    {
        if (!_stopped.Wait(TimeSpan.FromSeconds(8)))
            throw new TimeoutException("The Windows recognizer did not finish.");
        CheckError();
    }

    private void CheckError()
    {
        if (Volatile.Read(ref _error) is { } error) throw new InvalidOperationException(error);
    }

    private void ReadResult(nint evt, bool final)
    {
        nint result = 0;
        try
        {
            result = ReadHandle("recognizer_recognition_event_get_result", evt);
            if (ReadInt("result_get_reason", result) != (final ? 3 : 2)) return;
            Span<byte> text = stackalloc byte[32768];
            string words;
            fixed (byte* pointer = text)
            {
                ulong code = ((delegate* unmanaged<nint, byte*, uint, ulong>)
                    backend.Export("result_get_text"))(result, pointer, (uint)text.Length);
                Check(code, "Read recognized text");
                words = Marshal.PtrToStringUTF8((nint)pointer) ?? "";
            }
            double start = ReadTicks("result_get_offset", result) / (double)TimeSpan.TicksPerSecond;
            double end = start + ReadTicks("result_get_duration", result) / (double)TimeSpan.TicksPerSecond;
            onResult(final, words, start, end);
        }
        catch (Exception error) { Volatile.Write(ref _error, error.Message); }
        finally
        {
            Release("recognizer_result_handle_release", result);
            Release("recognizer_event_handle_release", evt);
        }
    }

    private void ConfigureForSpeakerTurns(nint config)
    {
        nint bag = ReadHandle("speech_config_get_property_bag", config);
        try
        {
            var set = (delegate* unmanaged<nint, int, nint, byte*, ulong>)backend.Export("property_bag_set_string");
            fixed (byte* pause = "400\0"u8, maxLength = "7000\0"u8, strategy = "Time\0"u8)
            {
                set(bag, 9002, 0, pause);
                set(bag, 9003, 0, maxLength);
                set(bag, 9004, 0, strategy);
            }
        }
        finally { Release("property_bag_release", bag); }
    }

    private void ReadCancellation(nint evt)
    {
        nint result = 0;
        try
        {
            result = ReadHandle("recognizer_recognition_event_get_result", evt);
            if (ReadInt("result_get_reason_canceled", result) == 1)
            {
                int code = ReadInt("result_get_canceled_error_code", result);
                Volatile.Write(ref _error, $"Windows canceled recognition (error {code}).");
            }
        }
        catch (Exception error) { Volatile.Write(ref _error, error.Message); }
        finally
        {
            Release("recognizer_result_handle_release", result);
            Release("recognizer_event_handle_release", evt);
        }
    }

    private nint Create(string api, nint value)
    {
        nint handle = 0;
        Check(((delegate* unmanaged<nint*, nint, ulong>)backend.Export(api))(&handle, value), api);
        return handle;
    }

    private nint ReadHandle(string api, nint owner)
    {
        nint handle = 0;
        Check(((delegate* unmanaged<nint, nint*, ulong>)backend.Export(api))(owner, &handle), api);
        return handle;
    }

    private int ReadInt(string api, nint owner)
    {
        int value = 0;
        Check(((delegate* unmanaged<nint, int*, ulong>)backend.Export(api))(owner, &value), api);
        return value;
    }

    private ulong ReadTicks(string api, nint owner)
    {
        ulong value = 0;
        Check(((delegate* unmanaged<nint, ulong*, ulong>)backend.Export(api))(owner, &value), api);
        return value;
    }

    private void Subscribe(string api, SpeechCallback callback)
    {
        _callbacks.Add(callback);
        var subscribe = (delegate* unmanaged<nint, nint, nint, ulong>)backend.Export(api);
        Check(subscribe(_recognizer, Marshal.GetFunctionPointerForDelegate(callback), 0), api);
    }

    private ulong Call(string api, nint handle) => ((delegate* unmanaged<nint, ulong>)backend.Export(api))(handle);

    private void Release(string api, nint handle)
    {
        if (handle != 0) Call(api, handle);
    }

    private static void Check(ulong code, string operation)
    {
        if (code != 0) throw new InvalidOperationException($"{operation} failed (0x{code:X}).");
    }

    public void Dispose()
    {
        if (_running && !_stopped.IsSet)
            Call("recognizer_stop_continuous_recognition", _recognizer);
        Release("recognizer_handle_release", _recognizer);
        Release("audio_config_release", _audioConfig);
        Release("audio_stream_release", _stream);
        Release("audio_stream_format_release", _format);
        backend.ReleaseConfig(_sharedConfig);
        GC.KeepAlive(_callbacks);
        _stopped.Dispose();
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SpeechCallback(nint recognizer, nint evt, nint context);
}
