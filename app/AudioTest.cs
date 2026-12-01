using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Media;

namespace RSPAudioRecorder;

/// <summary>
/// Settings' "Test mic" / "Play test sound": runs the capture core without saving
/// anything (--no-wav --no-sources) and reads the live PC-audio and microphone levels
/// it publishes, the same way a real transcript does.
/// </summary>
internal sealed class LevelProbe : IDisposable
{
    private readonly string _id = "probe" + Environment.ProcessId;
    private Process? _core;
    private EventWaitHandle? _stop;
    private MemoryMappedFile? _map;
    private MemoryMappedViewAccessor? _levels;

    public bool Running => _core is { HasExited: false };
    public string? MicId { get; private set; }

    /// <summary>Starts capturing from <paramref name="micId"/> (empty: the Windows default). Returns an error, or null.</summary>
    public string? Start(string micId)
    {
        Stop();
        try
        {
            string stopName = $@"Local\RSPAudioStop_{_id}";
            _stop = new EventWaitHandle(false, EventResetMode.ManualReset, stopName);
            _stop.Reset();
            _map = MemoryMappedFile.CreateOrOpen($@"Local\RSPAudioLevels_{_id}", 8);
            _levels = _map.CreateViewAccessor(0, 8);
            _levels.Write(0, 0f);
            _levels.Write(4, 0f);

            // The output name is required but nothing is written with --no-wav.
            var dummy = Path.Combine(Path.GetTempPath(), "rsp-transcriber-test.wav");
            var args = $"\"{dummy}\" --stop-event \"{stopName}\" --control-id \"{_id}\" --no-wav --no-sources" +
                       (micId.Length > 0 ? $" --mic-id \"{micId}\"" : "");
            var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "pedro-audio-recorder-core.exe"), args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            };
            _core = Process.Start(psi);
            if (_core == null) { Stop(); return "The audio test could not start."; }
            _core.ErrorDataReceived += (_, _) => { };
            _core.OutputDataReceived += (_, _) => { };
            _core.BeginErrorReadLine();
            _core.BeginOutputReadLine();
            MicId = micId;
            return null;
        }
        catch (Exception ex)
        {
            Stop();
            return "The audio test could not start: " + ex.Message;
        }
    }

    /// <summary>Short-term RMS (0..1) of PC audio and microphone.</summary>
    public (float pc, float mic) Levels
    {
        get
        {
            var l = _levels;
            if (l == null) return (0, 0);
            try { return (l.ReadSingle(0), l.ReadSingle(4)); }
            catch (ObjectDisposedException) { return (0, 0); }
        }
    }

    public void Stop()
    {
        if (_core != null)
        {
            try
            {
                _stop?.Set();
                if (!_core.WaitForExit(2000)) _core.Kill();
            }
            catch { }
            _core.Dispose();
            _core = null;
        }
        _stop?.Dispose(); _stop = null;
        _levels?.Dispose(); _levels = null;
        _map?.Dispose(); _map = null;
        MicId = null;
    }

    public void Dispose() => Stop();

    /// <summary>Meter position (0..1) for an RMS level: -60 dB .. 0 dB.</summary>
    public static double Meter(float rms)
    {
        if (rms <= 0.000_001f) return 0;
        double db = 20 * Math.Log10(rms);
        return Math.Clamp((db + 60) / 60, 0, 1);
    }

    private static byte[]? _tone;

    /// <summary>Plays a short two-note chime on the default output device.</summary>
    public static void PlayTestSound()
    {
        _tone ??= MakeTone();
        var player = new SoundPlayer(new MemoryStream(_tone));
        player.Play();   // asynchronous
    }

    /// <summary>16-bit mono 44.1 kHz WAV: 660 Hz then 880 Hz, 0.45 s each, with soft edges.</summary>
    private static byte[] MakeTone()
    {
        const int rate = 44100;
        const double noteSeconds = 0.45, fade = 0.03, volume = 0.3;
        int noteSamples = (int)(rate * noteSeconds), n = noteSamples * 2;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8.ToArray()); w.Write(36 + n * 2); w.Write("WAVEfmt "u8.ToArray());
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(n * 2);
        for (int i = 0; i < n; i++)
        {
            int k = i % noteSamples;
            double freq = i < noteSamples ? 660 : 880, t = (double)k / rate;
            double env = Math.Min(1, Math.Min(t / fade, (noteSeconds - t) / fade));
            w.Write((short)(Math.Sin(2 * Math.PI * freq * t) * env * volume * short.MaxValue));
        }
        w.Flush();
        return ms.ToArray();
    }
}
