using System.Diagnostics;
using System.IO;
using System.Text.Json;
using SherpaOnnx;

namespace RSPAudioRecorder;

internal sealed record SpeakerTurn(double Start, double End, int Speaker);

internal static class PcSpeakerDiarization
{
    private static string Model(string file) => Path.Combine(AppContext.BaseDirectory, "diarization", file);
    public static bool ModelsAvailable => File.Exists(Model("segmentation.onnx")) && File.Exists(Model("embedding.onnx"));

    public static Process? TryStart(string source, string transcript, int capturePid, int speechPid)
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "RSP Supply Transcriber.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string arg in new[] { "--diarize-pc", source, transcript, capturePid.ToString(), speechPid.ToString() })
                start.ArgumentList.Add(arg);
            return Process.Start(start);
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
        {
            MainWindow.Log($"Could not start PC speaker separation: {error.Message}");
            return null;
        }
    }

    public static int Run(string source, string transcript, int capturePid, int speechPid)
    {
        const string suffix = ".transcript.jsonl";
        if (!transcript.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(source), Path.GetFullPath(transcript[..^suffix.Length] + ".sources.wav"),
                StringComparison.OrdinalIgnoreCase))
            return 1;

        using var capture = FindProcess(capturePid);
        using var speech = FindProcess(speechPid);
        try
        {
            using var self = Process.GetCurrentProcess();
            self.PriorityClass = ProcessPriorityClass.Idle;
            return Analyze(source, transcript, capture);
        }
        catch (Exception error)
        {
            MainWindow.Log($"PC speaker separation failed: {error.GetType().Name}: {error.Message}");
            return 1;
        }
        finally
        {
            // The recognition worker can still need the final frames after capture closes.
            capture?.WaitForExit();
            speech?.WaitForExit();
            DeleteTemporaryAudio(source);
        }
    }

    private static Process? FindProcess(int pid)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            _ = process.Handle;
            return process;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            process?.Dispose();
            return null;
        }
    }

    private static int Analyze(string source, string transcript, Process? capture)
    {
        const int rate = WindowsSpeechStream.SampleRate;
        const int batch = 8 * rate;
        const int lookBack = 6 * rate;
        const int lookAhead = rate * 3 / 2;
        if (!ModelsAvailable) return 0;
        var session = new Session(transcript);
        var config = new OfflineSpeakerDiarizationConfig();
        config.Segmentation.Pyannote.Model = Model("segmentation.onnx");
        config.Segmentation.Pyannote.WindowShiftRatio = 0.35f;
        config.Segmentation.NumThreads = 1;
        config.Embedding.Model = Model("embedding.onnx");
        config.Embedding.NumThreads = 1;
        config.Clustering.Threshold = 0.7f;
        using var diarizer = new OfflineSpeakerDiarization(config);
        if (diarizer.SampleRate != rate)
            throw new InvalidOperationException("The speaker model does not support the capture sample rate.");
        using var embedder = new SpeakerEmbeddingExtractor(config.Embedding);
        using var audio = new WindowsSpeechWorker.SourceAudio(source);

        var turns = new List<SpeakerTurn>();
        var voices = new List<List<float[]>>();
        long committed = 0;
        bool dirty = false;
        while (true)
        {
            bool finished = capture == null || capture.HasExited;
            long frames = audio.AvailableFrames;
            if (frames - committed < batch && !finished)
            {
                if (dirty && File.Exists(transcript)) dirty = !SaveTurns(session.DiarizationPath, turns);
                Thread.Sleep(400);
                continue;
            }
            if (finished && frames - committed < rate / 3) break;

            long first = Math.Max(0, committed - lookBack);
            long end = Math.Min(frames, committed + batch);
            long through = finished && end == frames ? end : end - lookAhead;
            float[] samples = audio.ReadPcWindow(first, checked((int)(end - first)));
            if (samples.Any(sample => Math.Abs(sample) > 0.005f))
            {
                var candidates = diarizer.Process(samples)
                    .Where(t => t.Speaker >= 0 && float.IsFinite(t.Start) && float.IsFinite(t.End) && t.End > t.Start)
                    .Select(t => new SpeakerTurn(first / (double)rate + t.Start, first / (double)rate + t.End, t.Speaker))
                    .OrderBy(t => t.Start).ToArray();
                dirty |= CommitTurns(candidates, turns, voices, embedder, samples, first,
                    committed / (double)rate, through / (double)rate);
            }
            committed = through;
            if (dirty && File.Exists(transcript)) dirty = !SaveTurns(session.DiarizationPath, turns);
        }

        if (dirty && File.Exists(transcript)) SaveTurns(session.DiarizationPath, turns);
        MainWindow.Log($"PC speaker separation finished: {turns.Count} voice turns, {voices.Count} speakers.");
        return 0;
    }

    private sealed record Candidate(SpeakerTurn[] Turns, (int Speaker, double Seconds)[] Overlap);

    private static bool CommitTurns(SpeakerTurn[] candidates, List<SpeakerTurn> turns, List<List<float[]>> voices,
        SpeakerEmbeddingExtractor embedder, float[] samples, long first, double from, double through)
    {
        int initialCount = turns.Count;
        var prior = turns.Where(turn => turn.End > first / (double)WindowsSpeechStream.SampleRate).ToArray();
        var assigned = new List<(int Speaker, SpeakerTurn[] Turns)>();
        var groups = new List<Candidate>();
        foreach (var group in candidates.GroupBy(turn => turn.Speaker))
        {
            if (!group.Any(turn => turn.End > from && turn.Start < through)) continue;
            var overlap = prior.GroupBy(turn => turn.Speaker)
                .Select(old => (Speaker: old.Key, Seconds: old.Sum(a => group.Sum(b =>
                    SharedTime(a, b)))))
                .OrderByDescending(match => match.Seconds).Take(2).ToArray();
            groups.Add(new Candidate(group.ToArray(), overlap));
        }

        // The same voice can be split into separate local clusters. Only rule out sharing
        // a speaker number when the two clusters contain simultaneous speech.
        bool Conflicts(Candidate candidate, int speaker) => assigned.Any(match => match.Speaker == speaker &&
            match.Turns.Any(a => candidate.Turns.Any(b => SharedTime(a, b) > 0.2)));

        int AnchoredSpeaker(Candidate candidate)
        {
            var overlap = candidate.Overlap;
            return overlap.Length > 0 && overlap[0].Seconds >= 0.45 &&
                (overlap.Length == 1 || overlap[1].Seconds < overlap[0].Seconds * 0.6)
                ? overlap[0].Speaker : 0;
        }

        foreach (var candidate in groups.OrderByDescending(c => AnchoredSpeaker(c) != 0)
                     .ThenByDescending(c => c.Overlap.FirstOrDefault().Seconds))
        {
            int speaker = AnchoredSpeaker(candidate);
            bool anchored = speaker > 0 && !Conflicts(candidate, speaker);
            if (!anchored) speaker = 0;
            var longest = candidate.Turns.MaxBy(turn => turn.End - turn.Start)!;
            float[]? voice = EmbedVoice(embedder, samples, first, longest);
            if (!anchored && voice != null)
            {
                var matches = voices.Select((references, index) => (Speaker: index + 1,
                        Score: references.Select(reference => Similarity(voice, reference)).DefaultIfEmpty().Max()))
                    .Where(match => !Conflicts(candidate, match.Speaker))
                    .OrderByDescending(match => match.Score).Take(2).ToArray();
                if (matches.Length > 0 && matches[0].Score >= 0.52)
                {
                    // Two plausible matches are less useful than leaving this turn unlabeled.
                    if (matches.Length == 2 && matches[0].Score - matches[1].Score < 0.06) continue;
                    speaker = matches[0].Speaker;
                }
            }
            if (speaker == 0)
            {
                // A short fragment or a boundary artifact should never create a new voice.
                if (voice == null || longest.End - longest.Start < 1.35) continue;
                voices.Add([]);
                speaker = voices.Count;
            }
            if (voice != null) RememberVoice(voices[speaker - 1], voice, anchored);
            assigned.Add((speaker, candidate.Turns));
            foreach (var turn in candidate.Turns)
            {
                double start = Math.Max(turn.Start, from), end = Math.Min(turn.End, through);
                if (end > start) turns.Add(new SpeakerTurn(start, end, speaker));
            }
        }
        if (turns.Count == initialCount) return false;
        turns.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return true;
    }

    private static double SharedTime(SpeakerTurn a, SpeakerTurn b) =>
        Math.Max(0, Math.Min(a.End, b.End) - Math.Max(a.Start, b.Start));

    private static void RememberVoice(List<float[]> references, float[] voice, bool anchored)
    {
        if (references.Count > 0)
        {
            double similarity = references.Max(reference => Similarity(voice, reference));
            // Accept diverse examples when the same stretch of audio anchors the identity.
            // Otherwise require a strong voice match before adding to the profile.
            if (similarity > 0.92 || similarity < (anchored ? 0.38 : 0.64)) return;
        }
        const int maxReferences = 5;
        if (references.Count == maxReferences) references.RemoveAt(1);
        references.Add(voice);
    }

    private static float[]? EmbedVoice(SpeakerEmbeddingExtractor embedder, float[] samples, long first, SpeakerTurn turn)
    {
        const int rate = WindowsSpeechStream.SampleRate;
        int start = Math.Clamp((int)(turn.Start * rate - first), 0, samples.Length);
        int end = Math.Clamp((int)(turn.End * rate - first), start, samples.Length);
        if (end - start < rate * 3 / 4) return null;
        using var stream = embedder.CreateStream();
        stream.AcceptWaveform(rate, samples[start..Math.Min(end, start + rate * 3)]);
        stream.InputFinished();
        return embedder.IsReady(stream) ? embedder.Compute(stream) : null;
    }

    private static double Similarity(float[] voice, float[] other)
    {
        double cross = 0, a = 0, b = 0;
        for (int i = 0; i < voice.Length; i++)
        {
            cross += voice[i] * other[i];
            a += voice[i] * voice[i];
            b += other[i] * other[i];
        }
        return a > 0 && b > 0 ? cross / Math.Sqrt(a * b) : 0;
    }

    private static bool SaveTurns(string path, List<SpeakerTurn> turns)
    {
        string temp = path + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(turns));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        // The transcript viewer can be reading the previous snapshot.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        finally { DeleteTemporaryAudio(temp); }
    }

    public static void DeleteTemporaryAudio(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MainWindow.Log($"Temporary recording file cleanup failed: {error.Message}");
        }
    }
}
