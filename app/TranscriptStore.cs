using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace RSPAudioRecorder;

/// <summary>Audio sources identified by the transcript worker.</summary>
public static class Sources
{
    public const string Mic = "mic";
    public const string Pc = "pc";
    public const string WindowsAudio = "windows-audio";

    public static bool IsKnown(string source) => source is Mic or Pc or WindowsAudio;

    public static string Label(string? source) => source switch
    {
        Mic => "Microphone",
        Pc => "PC audio",
        WindowsAudio => "PC + mic",
        _ => "",
    };
}

public sealed record Segment(double Start, double End, string Text, string? Source);

/// <summary>
/// One recording's transcript: &lt;name&gt;.transcript.jsonl (append-only, written by
/// the Windows speech worker) plus &lt;name&gt;.live.json while the recording is running.
/// </summary>
public sealed class Session : INotifyPropertyChanged
{
    public string JsonlPath { get; }
    public string Stem { get; }
    public string WavPath => Stem + ".wav";
    public string LivePath => Stem + ".live.json";
    internal string DiarizationPath => Stem + ".diarization.json";
    private SpeakerTurn[] _pcTurns = [];
    private static readonly DateTime MissingDiarizationStamp = DateTime.FromFileTimeUtc(0);
    private DateTime _diarizationStamp = MissingDiarizationStamp;
    internal int DiarizationRevision { get; private set; }
    public List<Segment> Segments { get; } = new();
    public DateTime Started { get; private set; }
    public bool Done { get; private set; }
    /// <summary>The user emptied it with Clear transcript (an empty transcript that is kept on purpose).</summary>
    public bool Cleared { get; private set; }
    public string? Error { get; private set; }
    /// <summary>Languages heard, in the order they were locked (each source locks its own).</summary>
    public List<string> Languages { get; } = new();

    // Live state (from .live.json)
    public string LiveStatus { get; private set; } = "";
    public string LiveMessage { get; private set; } = "";
    public Dictionary<string, string> Partials { get; private set; } = new();
    /// <summary>Session time where each pending line begins (newer engines; missing: the end).</summary>
    public Dictionary<string, double> PartialStarts { get; private set; } = new();
    /// <summary>The live text in order, as (source, text) pieces (written by older versions).</summary>
    public List<(string? Source, string Text)> Parts { get; private set; } = new();
    private double _position;
    private double _finalDuration;
    private long _offset;
    private string _carry = "";
    private bool _isLive;

    public Session(string jsonlPath)
    {
        JsonlPath = jsonlPath;
        Stem = jsonlPath[..^".transcript.jsonl".Length];
        Started = GuessStart();
    }

    public bool IsLive
    {
        get => _isLive;
        private set { if (_isLive != value) { _isLive = value; Raise(); } }
    }

    public bool HasPartial => Partials.Values.Any(p => p.Length > 0);

    public double Duration => _finalDuration > 0 ? _finalDuration
        : Math.Max(_position, Segments.Count > 0 ? Segments.Max(s => s.End) : 0);

    public string DurationText => FormatDuration(Duration);
    public string TimeText => Started.ToString("h:mm tt", CultureInfo.CurrentCulture);

    /// <summary>Name the user gave this transcript (null: named by its start time).</summary>
    public string? CustomTitle { get; private set; }
    /// <summary>Sidebar card heading: the custom name, else the start time.</summary>
    public string CardTitle => CustomTitle ?? TimeText;
    public string DayLabel
    {
        get
        {
            var d = Started.Date;
            if (d == DateTime.Today) return "Today";
            if (d == DateTime.Today.AddDays(-1)) return "Yesterday";
            return d.Year == DateTime.Today.Year ? d.ToString("dddd, MMMM d") : d.ToString("MMMM d, yyyy");
        }
    }
    public string DateTitle
    {
        get
        {
            var english = CultureInfo.GetCultureInfo("en-US");
            int day = Started.Day;
            string suffix = day is 11 or 12 or 13 ? "th" : (day % 10) switch
            {
                1 => "st",
                2 => "nd",
                3 => "rd",
                _ => "th"
            };
            return Started.ToString("ddd, MMM d", english) + suffix + " · " + Started.ToString("h:mm tt", english);
        }
    }
    public string Title => CustomTitle ?? DateTitle;
    public int WordCount => Segments.Sum(s => s.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);

    public string Preview
    {
        get
        {
            if (Error != null && Segments.Count == 0) return "Transcription failed: " + Error;
            if (Segments.Count == 0)
            {
                var p = string.Join(" ", Partials.Values.Where(v => v.Length > 0));
                return IsLive ? (p.Length > 0 ? p : LiveMessage.Length > 0 ? LiveMessage + "…" : "Listening…")
                              : "No speech detected";
            }
            var sb = new StringBuilder();
            foreach (var s in Segments.OrderBy(s => s.Start)) { sb.Append(s.Text).Append(' '); if (sb.Length > 160) break; }
            return sb.ToString().Trim();
        }
    }

    public string FullText => string.Join(" ", Segments.Select(s => s.Text));

    /// <summary>Reads anything appended since the last call. Returns true if something changed.</summary>
    public bool Refresh()
    {
        bool changed = false;
        try
        {
            using var fs = new FileStream(JsonlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > _offset)
            {
                fs.Seek(_offset, SeekOrigin.Begin);
                var bytes = new byte[fs.Length - _offset];
                int n = fs.Read(bytes, 0, bytes.Length);
                _offset += n;
                var text = _carry + Encoding.UTF8.GetString(bytes, 0, n);
                int last = text.LastIndexOf('\n');
                _carry = last >= 0 ? text[(last + 1)..] : text;
                if (last >= 0)
                    foreach (var line in text[..last].Split('\n'))
                        changed |= Apply(line.Trim());
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        changed |= RefreshLive();
        changed |= RefreshSpeakers();
        changed |= RefreshDiarization();
        if (changed) RaiseAll();
        return changed;
    }

    private bool Apply(string line)
    {
        if (line.Length == 0) return false;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            switch (r.GetProperty("type").GetString())
            {
                case "meta":
                    if (r.TryGetProperty("started", out var st) && DateTime.TryParse(st.GetString(), out var dt))
                        Started = dt;
                    return true;
                case "language":
                    if (r.GetProperty("language").GetString() is { Length: > 0 } language && !Languages.Contains(language))
                        Languages.Add(language);
                    return true;
                case "segment":
                    string? source = r.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.String
                        ? src.GetString() : null;
                    Segments.Add(new Segment(r.GetProperty("start").GetDouble(), r.GetProperty("end").GetDouble(),
                                             r.GetProperty("text").GetString() ?? "", source));
                    return true;
                case "title":
                    var t = r.TryGetProperty("title", out var tt) ? tt.GetString()?.Trim() : null;
                    CustomTitle = string.IsNullOrEmpty(t) ? null : t;
                    return true;
                case "clear":
                    // The user cleared the transcript: everything before this line is dropped.
                    Segments.Clear();
                    Cleared = true;
                    return true;
                case "done":
                    Done = true;
                    _finalDuration = r.GetProperty("duration").GetDouble();
                    return true;
                case "error":
                    Error = r.GetProperty("message").GetString();
                    return true;
            }
        }
        catch (JsonException) { }
        catch (KeyNotFoundException) { }
        catch (InvalidOperationException) { }
        return false;
    }

    /// <summary>
    /// Clears the transcript text. A "clear" record is appended instead of rewriting the
    /// file, so this also works while a recording is live and its engine keeps appending.
    /// </summary>
    public bool ClearText()
    {
        try
        {
            File.AppendAllText(JsonlPath, JsonSerializer.Serialize(new { type = "clear" }) + "\n");
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        Refresh();
        return true;
    }

    /// <summary>Renames the transcript (appended, like Clear). Empty goes back to the start time.</summary>
    public bool SetTitle(string? title)
    {
        title = title?.Trim();
        if (string.IsNullOrEmpty(title) || title == DateTitle || title == TimeText) title = "";
        if ((CustomTitle ?? "") == title) return true;
        try
        {
            File.AppendAllText(JsonlPath, JsonSerializer.Serialize(new { type = "title", title }) + "\n");
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        Refresh();
        RaiseAll();
        return true;
    }

    /// <summary>Every file that belongs to this recording.</summary>
    public IEnumerable<string> Files => new[]
    {
        JsonlPath, WavPath, LivePath, Stem + ".sources.wav", Stem + ".live.json.tmp", SpeakersPath, DiarizationPath,
    }.Where(File.Exists);

    internal bool RefreshDiarization()
    {
        try
        {
            DateTime stamp = File.GetLastWriteTimeUtc(DiarizationPath);
            if (stamp == _diarizationStamp) return false;
            using var file = new FileStream(DiarizationPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _pcTurns = JsonSerializer.Deserialize<SpeakerTurn[]>(file) ?? [];
            _diarizationStamp = stamp;
            DiarizationRevision++;
            return true;
        }
        catch (FileNotFoundException)
        {
            bool hadTurns = _pcTurns.Length > 0;
            _pcTurns = [];
            _diarizationStamp = MissingDiarizationStamp;
            if (hadTurns) DiarizationRevision++;
            return hadTurns;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    internal int PcSpeaker(Segment segment)
    {
        if (segment.Source != Sources.Pc || _pcTurns.Length == 0 || segment.End <= segment.Start) return 0;

        var overlapBySpeaker = new Dictionary<int, double>();
        foreach (var turn in _pcTurns)
        {
            if (turn.Start >= segment.End) break;
            double overlap = Math.Min(turn.End, segment.End) - Math.Max(turn.Start, segment.Start);
            if (overlap > 0) overlapBySpeaker[turn.Speaker] = overlapBySpeaker.GetValueOrDefault(turn.Speaker) + overlap;
        }
        var top = overlapBySpeaker.OrderByDescending(pair => pair.Value).Take(2).ToArray();
        // Leave unclear or overlapping utterances unlabeled.
        if (top.Length == 0 || top[0].Value < Math.Min(0.35, (segment.End - segment.Start) * 0.45) ||
            (top.Length == 2 && top[1].Value > top[0].Value * 0.6)) return 0;
        return top[0].Key;
    }

    internal static string PcSpeakerLabel(int speaker) => $"Speaker {speaker}";

    // ---------------------------------------------------------------- speakers
    // A call transcript names its two sources: the agent (microphone) and the customer (PC audio).
    // Written by the app (MainWindow.ApplyCallInfo) from what the RSP Supply browser extension knows
    // about the Zoom call: <name>.speakers.json = {"mic": "...", "pc": "...", "pcDetail": "..."}.
    public string SpeakersPath => Stem + ".speakers.json";
    private Dictionary<string, string> _speakers = new();
    private DateTime _speakersStamp;

    /// <summary>The name shown for a source: the call's agent / customer, else Microphone / PC audio.</summary>
    public string LabelFor(string? source) =>
        source != null && _speakers.TryGetValue(source, out var name) && name.Length > 0 ? name : Sources.Label(source);

    /// <summary>Extra detail for a source's label (the customer's number), or "".</summary>
    public string DetailFor(string? source) =>
        source == Sources.Pc && _speakers.TryGetValue("pcDetail", out var d) ? d : "";

    public Dictionary<string, string> Speakers => new(_speakers);

    /// <summary>Reloads the speaker names if the file changed. True when they changed.</summary>
    public bool RefreshSpeakers()
    {
        try
        {
            if (!File.Exists(SpeakersPath)) { bool had = _speakers.Count > 0; _speakers = new(); return had; }
            var stamp = File.GetLastWriteTimeUtc(SpeakersPath);
            if (stamp == _speakersStamp) return false;
            _speakersStamp = stamp;
            var next = new Dictionary<string, string>();
            using var doc = JsonDocument.Parse(File.ReadAllText(SpeakersPath));
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { } v) next[p.Name] = v.Trim();
            _speakers = next;
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (JsonException) { return false; }
    }

    /// <summary>Merges names into <name>.speakers.json (an empty value never erases a known one).</summary>
    public bool SaveSpeakers(IDictionary<string, string> names)
    {
        RefreshSpeakers();
        var merged = new Dictionary<string, string>(_speakers);
        foreach (var (k, v) in names)
            if (!string.IsNullOrWhiteSpace(v)) merged[k] = v.Trim();
        if (merged.Count == _speakers.Count && merged.All(kv => _speakers.TryGetValue(kv.Key, out var old) && old == kv.Value)) return false;
        try
        {
            File.WriteAllText(SpeakersPath, JsonSerializer.Serialize(merged));
            _speakers = merged;
            _speakersStamp = File.GetLastWriteTimeUtc(SpeakersPath);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private bool RefreshLive()
    {
        bool live = false;
        string status = "", message = "";
        var partials = new Dictionary<string, string>();
        var partialStarts = new Dictionary<string, double>();
        var parts = new List<(string? Source, string Text)>();
        if (!Done && File.Exists(LivePath))
        {
            try
            {
                using var fs = new FileStream(LivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                var r = doc.RootElement;
                status = r.GetProperty("status").GetString() ?? "";
                message = r.GetProperty("message").GetString() ?? "";
                if (r.TryGetProperty("partials", out var ps) && ps.ValueKind == JsonValueKind.Object)
                    foreach (var p in ps.EnumerateObject())
                        partials[p.Name] = p.Value.GetString() ?? "";
                else if (r.TryGetProperty("partial", out var single))
                    partials["mixed"] = single.GetString() ?? "";
                if (r.TryGetProperty("partialStarts", out var pst) && pst.ValueKind == JsonValueKind.Object)
                    foreach (var p in pst.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.Number) partialStarts[p.Name] = p.Value.GetDouble();
                if (r.TryGetProperty("parts", out var pa) && pa.ValueKind == JsonValueKind.Array)
                    foreach (var p in pa.EnumerateArray())
                        parts.Add((p.TryGetProperty("source", out var ps2) && ps2.ValueKind == JsonValueKind.String ? ps2.GetString() : null,
                                   p.GetProperty("text").GetString() ?? ""));
                _position = r.GetProperty("position").GetDouble();
                double updated = r.GetProperty("updated").GetDouble();
                // A worker that stopped updating (crashed) is no longer live.
                live = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - updated < 15;
            }
            catch (IOException) { return false; }          // being replaced; keep previous state
            catch (UnauthorizedAccessException) { return false; }
            catch (JsonException) { return false; }
            catch (KeyNotFoundException) { return false; }
            catch (InvalidOperationException) { return false; }
        }
        if (!live) { partials.Clear(); partialStarts.Clear(); parts.Clear(); }
        bool changed = live != IsLive || status != LiveStatus || message != LiveMessage
                       || !partials.OrderBy(k => k.Key).SequenceEqual(Partials.OrderBy(k => k.Key))
                       || !partialStarts.OrderBy(k => k.Key).SequenceEqual(PartialStarts.OrderBy(k => k.Key))
                       || !parts.SequenceEqual(Parts);
        IsLive = live;
        LiveStatus = status;
        LiveMessage = message;
        Partials = partials;
        PartialStarts = partialStarts;
        Parts = parts;
        return changed;
    }

    private DateTime GuessStart()
    {
        // audio-20261119-141400
        var name = Path.GetFileName(Stem);
        var digits = new string(name.Where(char.IsDigit).ToArray());
        if (digits.Length >= 14 && DateTime.TryParseExact(digits[..14], "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
            return dt;
        try { return File.GetCreationTime(JsonlPath); } catch { return DateTime.Now; }
    }

    /// <summary>12s, 1m 43s, 1h 2m 16s, 3d 2s: largest unit first, zero units left out.</summary>
    public static string FormatDuration(double seconds)
    {
        long total = (long)Math.Max(0, Math.Floor(seconds));
        if (total == 0) return "0s";
        var parts = new List<string>(4);
        long d = total / 86400, h = total / 3600 % 24, m = total / 60 % 60, s = total % 60;
        if (d > 0) parts.Add($"{d}d");
        if (h > 0) parts.Add($"{h}h");
        if (m > 0) parts.Add($"{m}m");
        if (s > 0) parts.Add($"{s}s");
        return string.Join(" ", parts);
    }

    public static string FormatTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    private void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

public static class TranscriptStore
{
    public static IEnumerable<string> Scan() =>
        ScanFolder(AppSettings.OutputFolder)
            .Concat(ScanFolder(AppSettings.LegacyHistoryFolder))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> ScanFolder(string folder)
    {
        if (!Directory.Exists(folder)) return Array.Empty<string>();
        try { return Directory.EnumerateFiles(Path.GetFullPath(folder), "*.transcript.jsonl").ToList(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }
}
