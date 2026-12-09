using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace RSPAudioRecorder;

internal static class WindowsSpeechWorker
{
    public static int Run(string[] args)
    {
        string? report = null;
        TranscriptOutput? output = null;
        try
        {
            var options = new Dictionary<string, string>();
            bool checkBackend = false, checkModel = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--check-backend") checkBackend = true;
                else if (args[i] == "--check-model") checkModel = true;
                else if (i + 1 < args.Length) options.Add(args[i], args[++i]);
                else throw new ArgumentException($"A value is required for {args[i]}.");
            }
            report = options.GetValueOrDefault("--report");
            string locale = options.GetValueOrDefault("--locale", "en-US");
            if (checkBackend)
            {
                string path = WindowsSpeechBackend.VerifyBackend();
                string version = FileVersionInfo.GetVersionInfo(path).FileVersion ?? "unknown";
                WriteReport(report, $"Windows Live Captions backend {version} verified (OS {Environment.OSVersion.Version}).");
                return 0;
            }
            if (checkModel)
            {
                using var backend = new WindowsSpeechBackend(locale);
                backend.Open();
                using var stream = new WindowsSpeechStream(backend, (_, _, _, _) => { });
                stream.Open();
                stream.Write(new byte[WindowsSpeechStream.SampleRate * 2]);
                stream.Finish();
                stream.WaitForCompletion();
                if (backend.Pack == null)
                    throw new InvalidOperationException("Windows did not verify the requested speech pack.");
                WriteReport(report, $"{WindowsSpeechBackend.ModelName(locale)} verified ({backend.Pack}).");
                return 0;
            }

            string wav = options["--wav"];
            output = new TranscriptOutput(wav);
            output.Append(new { type = "meta", audio = Path.GetFileName(wav), started = DateTimeOffset.Now.ToString("O") });
            output.Publish("loading", $"Loading {WindowsSpeechBackend.ModelName(locale)} speech pack");
            using var stop = EventWaitHandle.OpenExisting(options["--stop-event"]);
            using var pause = options.TryGetValue("--pause-event", out string? pauseName)
                ? EventWaitHandle.OpenExisting(pauseName) : null;
            using var parent = options.TryGetValue("--parent-pid", out string? parentId)
                ? Process.GetProcessById(int.Parse(parentId, System.Globalization.CultureInfo.InvariantCulture)) : null;
            Record(wav, locale, output, stop, pause, parent, options.GetValueOrDefault("--speaker-turns") == "1");
            return 0;
        }
        catch (Exception error)
        {
            MainWindow.Log($"speech worker failed: {error}");
            if (output != null)
            {
                output.Append(new { type = "error", message = error.Message });
                output.Done();
            }
            WriteReport(report, error.Message);
            return 1;
        }
        finally { output?.Dispose(); }
    }

    private static void Record(string wav, string locale, TranscriptOutput output,
        EventWaitHandle stop, EventWaitHandle? pause, Process? parent, bool shorterTurns)
    {
        using var backend = new WindowsSpeechBackend(locale);
        backend.Open();
        var results = new ConcurrentQueue<(string Source, bool Final, string Text, double Start, double End)>();
        using var pc = new WindowsSpeechStream(backend, (final, text, start, end) => results.Enqueue(("pc", final, text, start, end)), shorterTurns);
        using var mic = new WindowsSpeechStream(backend, (final, text, start, end) => results.Enqueue(("mic", final, text, start, end)));
        bool micFailed = false;

        void MicError(Exception error)
        {
            micFailed = true;
            output.Append(new { type = "error", message = $"Microphone transcription failed: {error.Message}" });
        }

        try { mic.Open(); }
        catch (Exception error) { MicError(error); }
        pc.Open();

        using var audio = new SourceAudio(Path.ChangeExtension(wav, ".sources.wav"));
        var waiting = Stopwatch.StartNew();
        bool verified = false;
        void ApplyResults()
        {
            if (!verified)
            {
                if (backend.Pack is not { } package) return;
                foreach (string source in micFailed ? new[] { "pc" } : new[] { "pc", "mic" })
                {
                    output.Append(new { type = "model", model = WindowsSpeechBackend.ModelName(locale), device = "windows", package, source });
                    output.Append(new { type = "language", language = locale, probability = 1.0, source });
                }
                verified = true;
            }
            while (results.TryDequeue(out var result))
            {
                if (result.Final && result.Text.Length > 0)
                {
                    output.Append(new { type = "segment", start = Math.Round(result.Start, 2), end = Math.Round(result.End, 2),
                        text = result.Text, source = result.Source });
                    output.SetPartial(result.Source, "", 0);
                }
                else if (!result.Final)
                    output.SetPartial(result.Source, result.Text, result.Start);
            }
            if (micFailed) output.SetPartial("mic", "", 0);
        }

        void FeedAudio()
        {
            while (audio.Read())
            {
                pc.Write(audio.Pc);
                if (!micFailed)
                {
                    try { mic.Write(audio.Mic); }
                    catch (Exception error) { MicError(error); }
                }
                output.Position = audio.Duration;
            }
        }

        while (!stop.WaitOne(0) && parent?.HasExited != true)
        {
            FeedAudio();
            if (!audio.IsOpen && waiting.Elapsed.TotalSeconds > 5)
                throw new InvalidOperationException("The recorder did not provide separate audio tracks.");
            ApplyResults();
            if (!verified && waiting.Elapsed.TotalSeconds > 15)
                throw new InvalidOperationException("Windows did not confirm loading the selected speech pack.");
            if (verified && audio.IsOpen)
            {
                string message = pause?.WaitOne(0) == true ? "Paused"
                    : micFailed ? "Listening to system audio. Microphone transcription unavailable."
                    : "Listening to PC audio and microphone";
                output.Publish("listening", message);
            }
            stop.WaitOne(150);
        }

        output.Publish("finishing", "Finishing transcript");
        Thread.Sleep(600); // Give the recorder time to flush the last complete frames.
        FeedAudio();
        pc.Finish();
        if (!micFailed)
        {
            try { mic.Finish(); }
            catch (Exception error) { MicError(error); }
        }
        pc.WaitForCompletion();
        if (!micFailed)
        {
            try { mic.WaitForCompletion(); }
            catch (Exception error) { MicError(error); }
        }
        ApplyResults();
        if (!verified) throw new InvalidOperationException("Windows did not confirm loading the selected speech pack.");
        output.Done();
    }

    private static void WriteReport(string? path, string text)
    {
        if (path != null) File.WriteAllText(path, text);
        else Console.Error.WriteLine(text);
    }

    private sealed class TranscriptOutput(string wav) : IDisposable
    {
        private readonly string _file = Path.ChangeExtension(wav, ".transcript.jsonl");
        private readonly string _live = Path.ChangeExtension(wav, ".live.json");
        private readonly Dictionary<string, string> _partials = [];
        private readonly Dictionary<string, double> _starts = [];
        public double Position { get; set; }

        public void Append<T>(T item) => File.AppendAllText(_file, JsonSerializer.Serialize(item) + "\n");
        public void Done() => Append(new { type = "done", duration = Math.Round(Position, 2) });

        public void SetPartial(string source, string text, double start)
        {
            _partials[source] = text;
            if (text.Length == 0) _starts.Remove(source);
            else _starts[source] = Math.Round(start, 2);
        }

        public void Publish(string status, string message)
        {
            try
            {
                string tmp = _live + ".tmp";
                var snapshot = new { status, message, partials = _partials, partialStarts = _starts,
                    position = Math.Round(Position, 2), updated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 };
                File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot));
                File.Move(tmp, _live, overwrite: true);
            }
            // Windows can return access denied when the viewer holds the destination open,
            // even though it opened the file with FileShare.Delete. The next tick tries again.
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            foreach (string path in new[] { _live, _live + ".tmp" })
            {
                try { File.Delete(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal sealed class SourceAudio(string path) : IDisposable
    {
        private const int HeaderSize = 44;
        private const int FrameSize = 4;
        private readonly byte[] _stereo = new byte[WindowsSpeechStream.SampleRate * FrameSize];
        private readonly byte[] _pc = new byte[WindowsSpeechStream.SampleRate * 2];
        private readonly byte[] _mic = new byte[WindowsSpeechStream.SampleRate * 2];
        private FileStream? _file;
        private long _frames;
        private int _bytesPerChannel;
        public bool IsOpen => _file != null;
        public long AvailableFrames => (_file != null || TryOpen()) ? (_file!.Length - HeaderSize) / FrameSize : 0;
        public ReadOnlySpan<byte> Pc => _pc.AsSpan(0, _bytesPerChannel);
        public ReadOnlySpan<byte> Mic => _mic.AsSpan(0, _bytesPerChannel);
        public double Duration => _frames / (double)WindowsSpeechStream.SampleRate;

        public float[] ReadPcWindow(long firstFrame, int count)
        {
            var samples = new float[count];
            var file = _file!;
            file.Position = HeaderSize + firstFrame * FrameSize;
            int offset = 0;
            while (offset < count)
            {
                int frames = Math.Min(_stereo.Length / FrameSize, count - offset);
                file.ReadExactly(_stereo.AsSpan(0, frames * FrameSize));
                for (int i = 0; i < frames; i++)
                    samples[offset++] = BinaryPrimitives.ReadInt16LittleEndian(_stereo.AsSpan(i * FrameSize)) / 32768f;
            }
            return samples;
        }

        public bool Read()
        {
            if (_file == null && !TryOpen()) return false;
            var file = _file!;
            long available = Math.Min(_stereo.Length, file.Length - file.Position);
            int length = (int)(available / FrameSize * FrameSize);
            if (length <= 0) return false;
            file.ReadExactly(_stereo.AsSpan(0, length));
            for (int i = 0; i < length; i += FrameSize)
            {
                int j = i / 2;
                _pc[j] = _stereo[i];
                _pc[j + 1] = _stereo[i + 1];
                _mic[j] = _stereo[i + 2];
                _mic[j + 1] = _stereo[i + 3];
            }
            _bytesPerChannel = length / 2;
            _frames += length / FrameSize;
            return true;
        }

        private bool TryOpen()
        {
            if (!File.Exists(path)) return false;
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                if (file.Length < HeaderSize) return false;
                Span<byte> header = stackalloc byte[HeaderSize];
                file.ReadExactly(header);
                // The capture core reserves the header before it writes the format.
                if (!header[..4].SequenceEqual("RIFF"u8)) return false;
                if (!header[8..16].SequenceEqual("WAVEfmt "u8) || !header[36..40].SequenceEqual("data"u8)
                    || BinaryPrimitives.ReadUInt16LittleEndian(header[20..]) != 1
                    || BinaryPrimitives.ReadUInt16LittleEndian(header[22..]) != 2
                    || BinaryPrimitives.ReadUInt32LittleEndian(header[24..]) != WindowsSpeechStream.SampleRate
                    || BinaryPrimitives.ReadUInt16LittleEndian(header[34..]) != 16)
                    throw new InvalidDataException("The recorder did not provide a 16 kHz PCM stereo source file.");
                _file = file;
                return true;
            }
            finally { if (_file == null) file.Dispose(); }
        }

        public void Dispose() => _file?.Dispose();
    }
}
