using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
namespace RSPAudioRecorder;

/// <summary>
/// Drives pedro-audio-recorder-core.exe (capture + mix) and live_transcriber.py
/// (selected speech engine) through named events and a shared level buffer.
/// </summary>
internal sealed class Recorder
{
    public enum RecState { Idle, Recording, Paused }

    public RecState State { get; private set; } = RecState.Idle;
    public string? Output { get; private set; }
    public string? LastSaved { get; private set; }
    public bool TranscriberRunning { get; private set; }

    private Process? _core;
    private Process? _windowsCaptionWorker;
    private string? _temporaryCaptionSources;
    private EventWaitHandle? _stop, _pause;
    private MemoryMappedFile? _levelsMap;
    private MemoryMappedViewAccessor? _levels;
    private readonly Stopwatch _clock = new();

    private static string Dir => AppContext.BaseDirectory;
    private static readonly object CoreLogLock = new();
    private static readonly string Id = Environment.ProcessId.ToString();

    public TimeSpan Elapsed => _clock.Elapsed;

    /// <summary>Short-term RMS (0..1) of PC audio and microphone, written by the core every ~10 ms.</summary>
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

    public float Level { get { var (pc, mic) = Levels; return Math.Max(pc, mic); } }

    /// <summary>Starts a recording. Returns an error message, or null.</summary>
    /// <param name="saveAudio">Keep the mixed recording as &lt;name&gt;.wav (otherwise transcript only).</param>
    public string? Start(string fileName, bool saveAudio)
    {
        if (_core != null) return null;
        var folder = AppSettings.OutputFolder;
        Directory.CreateDirectory(folder);
        string name = string.IsNullOrWhiteSpace(fileName) || fileName == "(timestamp)"
            ? $"audio-{DateTime.Now:yyyyMMdd-HHmmss}.wav" : fileName.Trim();
        string output = name.IndexOfAny(new[] { '\\', '/' }) >= 0 ? name : Path.Combine(folder, name);
        if (!Path.HasExtension(output)) output += ".wav";
        output = NextRecordingPath(Path.GetFullPath(output));

        string stopName = $@"Local\RSPAudioStop_{Id}", pauseName = $@"Local\RSPAudioPause_{Id}";
        try
        {
            _stop = new EventWaitHandle(false, EventResetMode.ManualReset, stopName);
            _pause = new EventWaitHandle(false, EventResetMode.ManualReset, pauseName);
            _stop.Reset();
            _pause.Reset();
            _levelsMap = MemoryMappedFile.CreateOrOpen($@"Local\RSPAudioLevels_{Id}", 8);
            _levels = _levelsMap.CreateViewAccessor(0, 8);
            _levels.Write(0, 0f);
            _levels.Write(4, 0f);
        }
        catch (Exception ex)
        {
            Cleanup();
            return "Control setup failed: " + ex.Message;
        }

        var core = Path.Combine(Dir, "pedro-audio-recorder-core.exe");
        var args = $"\"{output}\" --stop-event \"{stopName}\" --pause-event \"{pauseName}\" --control-id \"{Id}\"" +
                   (AppSettings.MicDeviceId.Length > 0 ? $" --mic-id \"{AppSettings.MicDeviceId}\"" : "") +
                   (saveAudio ? "" : " --no-wav");
        try
        {
            var psi = new ProcessStartInfo(core, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            _core = Process.Start(psi);
            if (_core != null)
            {
                // The core reports device and file problems on stderr: keep them for diagnosis.
                var log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RSP-Audio-Recorder", "core.log");
                Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                _core.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    try { lock (CoreLogLock) File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss} {e.Data}{Environment.NewLine}"); } catch (IOException) { }
                };
                _core.BeginErrorReadLine();
                MainWindow.Log($"recording started: {output} (audio={saveAudio}) core pid={_core.Id}");
            }
        }
        catch (Exception ex)
        {
            Cleanup();
            return "Recorder start failed: " + ex.Message;
        }

        Output = output;
        State = RecState.Recording;
        _clock.Restart();
        _windowsCaptionWorker = StartTranscriber(output, stopName, pauseName);
        TranscriberRunning = _windowsCaptionWorker != null;
        _temporaryCaptionSources = Path.ChangeExtension(output, ".sources.wav");
        return null;
    }

    private static string NextRecordingPath(string requested)
    {
        var stem = Path.ChangeExtension(requested, null)!;
        var extension = Path.GetExtension(requested);
        var candidate = requested;
        for (int suffix = 2; HasRecordingFiles(candidate); suffix++)
            candidate = $"{stem} ({suffix}){extension}";
        return candidate;
    }

    private static bool HasRecordingFiles(string path) =>
        File.Exists(path) || File.Exists(Path.ChangeExtension(path, ".transcript.jsonl")) ||
        File.Exists(Path.ChangeExtension(path, ".sources.wav")) || File.Exists(Path.ChangeExtension(path, ".speakers.json")) ||
        File.Exists(Path.ChangeExtension(path, ".live.json")) || File.Exists(Path.ChangeExtension(path, ".live.json.tmp"));

    public void TogglePause()
    {
        if (_core == null) return;
        if (State == RecState.Recording)
        {
            _pause!.Set();
            _clock.Stop();
            State = RecState.Paused;
        }
        else if (State == RecState.Paused)
        {
            _pause!.Reset();
            _clock.Start();
            State = RecState.Recording;
        }
    }

    /// <summary>Stops and finalises the file. The transcriber finishes on its own.</summary>
    public async Task<string?> StopAsync()
    {
        if (_core == null) return null;
        _stop!.Set();
        var core = _core;
        var captions = _windowsCaptionWorker;
        var saved = Output;
        await Task.Run(() =>
        {
            if (!core.WaitForExit(5000)) { try { core.Kill(); } catch { } }
            WaitForWindowsCaptions(captions);
        });
        if (!ReferenceEquals(_core, core)) return saved;
        LastSaved = saved;
        MainWindow.Log($"recording stopped by user: {saved} exit={(core.HasExited ? core.ExitCode : -1)}");
        Cleanup();
        return saved;
    }

    /// <summary>Synchronous stop for app exit / sign-out.</summary>
    public void StopNow()
    {
        if (_core == null) return;
        _stop!.Set();
        if (!_core.WaitForExit(5000)) { try { _core.Kill(); } catch { } }
        WaitForWindowsCaptions(_windowsCaptionWorker);
        Cleanup();
    }

    /// <summary>True when the core exited by itself (device error etc.).</summary>
    public bool ExitedUnexpectedly(out int code)
    {
        code = 0;
        if (_core == null || !_core.HasExited) return false;
        code = _core.ExitCode;
        MainWindow.Log($"recording ended by itself: {Output} exit={code}");
        LastSaved = code == 0 ? Output : LastSaved;
        _stop?.Set();
        WaitForWindowsCaptions(_windowsCaptionWorker);
        Cleanup();
        return true;
    }

    private void Cleanup()
    {
        _windowsCaptionWorker?.Dispose();
        _windowsCaptionWorker = null;
        _core?.Dispose();
        _core = null;
        if (_temporaryCaptionSources is { } sources)
        {
            try { File.Delete(sources); }
            catch (IOException ex) { MainWindow.Log("Temporary caption audio cleanup failed: " + ex.Message); }
            catch (UnauthorizedAccessException ex) { MainWindow.Log("Temporary caption audio cleanup failed: " + ex.Message); }
            _temporaryCaptionSources = null;
        }
        _stop?.Dispose(); _stop = null;
        _pause?.Dispose(); _pause = null;
        _levels?.Dispose(); _levels = null;
        _levelsMap?.Dispose(); _levelsMap = null;
        _clock.Reset();
        State = RecState.Idle;
        TranscriberRunning = false;
    }

    // ------------------------------------------------------------------ devices

    /// <summary>A recording device. IsDefault: the Windows default communications device
    /// (the headset calls use), which the core records when no device is chosen.</summary>
    public sealed record MicDevice(string Id, string Name, bool IsDefault);

    /// <summary>Recording devices, from the core's --list-mics.</summary>
    public static List<MicDevice> ListMics()
    {
        var list = new List<MicDevice>();
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Dir, "pedro-audio-recorder-core.exe"), "--list-mics")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            using var p = Process.Start(psi);
            if (p == null) return list;
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var f = line.Split('\t');
                if (f.Length >= 3) list.Add(new MicDevice(f[0], f[1], f[2].Contains('c')));
            }
        }
        catch (Exception ex) { MainWindow.Log("list mics failed: " + ex.Message); }
        return list;
    }

    // ------------------------------------------------------------------ transcriber

    /// <summary>RSP_PYTHON, else the PythonPath setting, else the RSP-Transcript virtual environment.</summary>
    public static string? PythonPath()
    {
        foreach (var candidate in new[]
                 {
                     Environment.GetEnvironmentVariable("RSP_PYTHON"),
                     AppSettings.PythonPathOverride,
                     Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? "", "RSP-Transcript", ".venv", "Scripts", "python.exe"),
                 })
            if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate)) return candidate;
        return null;
    }

    private static string? ScriptPath()
    {
        foreach (var p in new[] { Path.Combine(Dir, "live_transcriber.py"), Path.Combine(Dir, "..", "transcriber", "live_transcriber.py") })
            if (File.Exists(p)) return Path.GetFullPath(p);
        return null;
    }

    private static void WaitForWindowsCaptions(Process? process)
    {
        if (process == null) return;
        try
        {
            if (!process.WaitForExit(20000))
            {
                process.Kill();
                process.WaitForExit(1000);
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static Process? StartTranscriber(string wav, string stopEvent, string pauseEvent)
    {
        string? py = PythonPath(), script = ScriptPath();
        if (py == null || script == null) return null;
        try
        {
            var start = new ProcessStartInfo(py) { UseShellExecute = false, CreateNoWindow = true };
            // Windows speech recognition is the only engine (Whisper was removed 2026-12-01).
            foreach (var arg in new[] { "-I", script, "--wav", wav, "--stop-event", stopEvent,
                         "--parent-pid", Id, "--engine", "windows-live-captions", "--pause-event", pauseEvent,
                         "--include-mic", "--locale", AppSettings.SpeechLanguage })
                start.ArgumentList.Add(arg);
            var p = Process.Start(start);
            if (p != null) { try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { } }
            return p;
        }
        catch (Exception ex)
        {
            MainWindow.Log("transcriber start failed: " + ex.Message);
            return null;
        }
    }
}
