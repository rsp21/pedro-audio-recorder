using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace RSPAudioRecorder;

public partial class MainWindow : Window
{
    private const int HotkeyId = 1;
    private const double SidebarWidth = 280;

    private readonly Recorder _recorder = new();
    private readonly ObservableCollection<Session> _sessions = new();
    private readonly Dictionary<string, Session> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly ListCollectionView _view;
    private readonly DispatcherTimer _ui, _fast, _slow;

    private IntPtr _hwnd;
    private bool _quitting;
    private bool _showHistory = true;
    private string _message = "";

    private Session? _current;
    private bool _follow;              // keep jumping to the live transcript
    private bool _selecting;           // selection change made by code, not the user
    private string _query = "";
    private bool _renaming;

    // Incremental rendering state for the current session.
    private int _rendered;
    private double _lastRenderedStart;
    private Paragraph? _lastPara;
    private string? _lastParaSource;
    private int _lastPcSpeaker;
    private int _lastFinalParagraphLength;
    private int _renderedDiarizationRevision;
    private readonly List<(Paragraph host, Inline inline, Paragraph? ownBlock)> _partials = new();

    // In-app playback of the selected recording.
    private readonly MediaPlayer _player = new();
    private string? _loadedAudio;
    private bool _playing, _seekDragging, _seekFromCode;

    private static readonly Brush FaintBrush = Frozen("#9CA3AF");
    private static readonly Brush MutedBrush = Frozen("#6B7280");
    private static readonly Brush HighlightBrush = Frozen("#FDE68A");
    private static readonly Brush LiveBrush = Frozen("#DC2626");
    private static readonly Brush LiveHoverBrush = Frozen("#B91C1C");
    private static readonly Brush LiveSoftBrush = Frozen("#FEF2F2");
    private static readonly Brush AccentBrush = Frozen("#2563EB");
    private static readonly Brush AccentHoverBrush = Frozen("#1D4ED8");
    private static readonly Brush AmberBrush = Frozen("#B45309");
    private static readonly Brush AmberSoftBrush = Frozen("#FFFBEB");
    private static readonly Brush GreySoftBrush = Frozen("#F3F4F6");
    private static readonly Brush MicSoftBrush = Frozen("#EFF4FF");
    private static readonly Brush PcSoftBrush = Frozen("#F3EEFF");
    private static readonly Brush[] PcSpeakerBrushes =
    [
        Frozen("#EEE5FC"), Frozen("#DCF3E3"), Frozen("#FFE9D7"), Frozen("#FBE4EE"),
        Frozen("#FBF0CA"), Frozen("#D9F0ED"), Frozen("#EFE4F0"), Frozen("#E9EFCF"),
    ];

    public MainWindow()
    {
        InitializeComponent();

        var cvs = (CollectionViewSource)Resources["SessionsView"];
        cvs.Source = _sessions;
        _view = (ListCollectionView)cvs.View;
        _view.SortDescriptions.Add(new SortDescription(nameof(Session.Started), ListSortDirection.Descending));
        _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Session.DayLabel)));
        _view.Filter = o => Matches((Session)o);

        _ui = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => UiTick(), Dispatcher);
        _fast = new DispatcherTimer(TimeSpan.FromMilliseconds(350), DispatcherPriority.Background, (_, _) => FastTick(), Dispatcher);
        _slow = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => Rescan(), Dispatcher);

        _player.MediaOpened += (_, _) => UpdatePlayer();
        _player.MediaEnded += (_, _) => { _player.Pause(); _player.Position = TimeSpan.Zero; SetPlaying(false); };
        _player.MediaFailed += (_, e) => { Log("playback failed: " + e.ErrorException?.Message); CloseAudio(); };

        Closing += OnClosing;
        StateChanged += (_, _) =>
        {
            // A maximised borderless window overhangs the screen by the resize border.
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        };
        PreviewKeyDown += OnPreviewKeyDown;
        SizeChanged += OnSizeChanged;
        // A table in a RichTextBox sizes its star column from the page width, which
        // is unbounded unless set: keep it equal to the visible width.
        Doc.SizeChanged += (_, _) => FitBubbles();
    }

    // ================================================================== background app

    /// <summary>Creates the (hidden) window: tool-window style, rounded corners, global hotkey.</summary>
    public void InitializeBackground()
    {
        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        Native.MakeToolWindow(this);
        Native.RoundCorners(this);
        HwndSource.FromHwnd(_hwnd)!.AddHook(WndProc);
        RegisterHotkey();

        ApplyHistory(AppSettings.ShowHistory);
        var wa = SystemParameters.WorkArea;
        // The size the agent left it at last time; the first time, the narrowest it can be.
        int savedWidth = AppSettings.WindowWidth, savedHeight = AppSettings.WindowHeight;
        Width = savedWidth >= MinWidth ? savedWidth : MinWidth;
        if (savedHeight >= MinHeight) Height = savedHeight;
        Width = Math.Min(Width, wa.Width - 40);
        Height = Math.Min(Height, wa.Height - 40);
        _sizeReady = true;
        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Top + (wa.Height - Height) / 2;

        Rescan();
        Select(null);   // opens on a blank page; past transcripts are in the history (Ctrl+B)
        _ui.Start();
        _fast.Start();
        _slow.Start();
        UpdateRecorderUi();
    }

    private bool RegisterHotkey()
    {
        bool ok = Native.RegisterHotkey(_hwnd, HotkeyId, AppSettings.DefaultHotkey);
        Log($"hotkey {Native.HotkeyText(AppSettings.DefaultHotkey)} registered={ok} hwnd={_hwnd}");
        return ok;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            Toggle();
        }
        return IntPtr.Zero;
    }

    internal static void Log(string message)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RSP-Audio-Recorder");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "app.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (IOException) { }
    }

    private void Toggle()
    {
        if (OwnedWindows.Count > 0) { OwnedWindows[0].Activate(); return; }
        // WPF's IsActive can be stale for a hidden tool window; ask Windows.
        if (IsVisible && Native.GetForegroundWindow() == _hwnd) Hide();
        else ShowFront();
    }

    public void ShowFront()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Native.SetForegroundWindow(_hwnd);
        Focus();
        Rescan();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_quitting) return;
        e.Cancel = true;   // closing only hides; the app keeps listening for the shortcut
        PauseAudio();
        Hide();
    }

    public void QuitApp()
    {
        if (_quitting) return;
        _quitting = true;
        _notesRequest?.Cancel();
        SaveAndStop();
        CloseAudio();
        Native.UnregisterHotkey(_hwnd, HotkeyId);
        Close();
        Application.Current.Shutdown();
    }

    public void SaveAndStop() => _recorder.StopNow();

    // ================================================================== AI: Suggest
    // What to say or ask next, from the transcript so far, on the agent's ChatGPT plan (CallAssist).

    private CancellationTokenSource? _suggestCts;

    private async void Suggest_Click(object sender, RoutedEventArgs e)
    {
        var s = _current;
        SuggestPanel.Visibility = Visibility.Visible;
        if (s == null) { SuggestText.Text = "Start or open a transcript first."; SuggestStatus.Text = ""; return; }
        _suggestCts?.Cancel();
        var cts = _suggestCts = new CancellationTokenSource(TimeSpan.FromMinutes(11));
        SuggestText.Text = "";
        SuggestButton.IsEnabled = SuggestAgainButton.IsEnabled = false;
        try
        {
            // ChatGPT is connected from the RSP Supply extension (Settings), not from here.
            if (!ChatGptAccount.Instance.SignedIn)
            {
                SuggestText.Text = ChatGptAccount.SignInHint;
                SuggestStatus.Text = "";
                return;
            }
            SuggestStatus.Text = "Thinking…";
            string said = await CallAssist.SuggestAsync(s, delta => { if (cts == _suggestCts) { SuggestText.AppendText(delta); SuggestText.ScrollToEnd(); } }, cts.Token);
            if (cts == _suggestCts) { SuggestText.Text = said; SuggestStatus.Text = ""; }
        }
        catch (AccountException ex) { if (cts == _suggestCts) { SuggestText.Text = ex.Message; SuggestStatus.Text = ""; } }
        catch (OperationCanceledException) { if (cts == _suggestCts) SuggestStatus.Text = "Stopped"; }
        catch (Exception ex)
        {
            Log($"suggest failed: {ex.GetType().Name}: {ex.Message}");
            if (cts == _suggestCts) { SuggestText.Text = "The suggestion failed: " + ex.Message; SuggestStatus.Text = ""; }
        }
        finally
        {
            if (cts == _suggestCts) SuggestButton.IsEnabled = SuggestAgainButton.IsEnabled = true;
        }
    }

    private void SuggestClose_Click(object sender, RoutedEventArgs e) => ClearSuggestion();

    private void ClearSuggestion()
    {
        _suggestCts?.Cancel();
        _suggestCts = null;
        SuggestButton.IsEnabled = SuggestAgainButton.IsEnabled = true;
        SuggestText.Text = "";
        SuggestStatus.Text = "";
        SuggestPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// For Post Call's follow-up email: the call transcript that started closest to the call's time
    /// (UTC, within 10 minutes). Without a time: the latest call transcript of the last 30 minutes.
    /// Call transcripts are the ones with speaker names (.speakers.json).
    /// </summary>
    public Task<Session?> FindCallSessionAsync(DateTime? callUtc) => Dispatcher.InvokeAsync(() =>
    {
        Rescan();
        var calls = _sessions.Where(x => File.Exists(x.SpeakersPath) && !x.IsLive).ToList();
        Session? found = null;
        if (callUtc is DateTime t)
        {
            var best = calls.OrderBy(x => Math.Abs((x.Started.ToUniversalTime() - t).TotalSeconds)).FirstOrDefault();
            if (best != null && Math.Abs((best.Started.ToUniversalTime() - t).TotalMinutes) <= 10) found = best;
        }
        else
        {
            found = calls.OrderByDescending(x => x.Started).FirstOrDefault(x => DateTime.Now - x.Started < TimeSpan.FromMinutes(30));
        }
        found?.Refresh();
        return found;
    }).Task;

    // ================================================================== calls
    // The RSP Supply browser extension reports Zoom phone calls (launcher\Program.cs, actions
    // "call-start" / "call-end"): outbound as soon as the agent dials, inbound when answered.
    // A call can start an idle recorder. An existing recording keeps its ownership and audio.

    public void CallStarted()
    {
        if (_stopping || _recorder.State != Recorder.RecState.Idle)
        {
            if (!_stopping && OwnsCurrentCallTranscript) _callsOnRecording++;
            Log("call started: keeping the current recording");
            return;
        }
        if (AppSettings.ShowOnCall)
        {
            ShowFront();
            BringAboveOtherWindows();
        }
        StartTranscript();
        _callStem = _recorder.State != Recorder.RecState.Idle && _recorder.Output is { } output ? Path.ChangeExtension(output, null) : null;
        if (_callStem != null)
        {
            _callsOnRecording = 1;
            _recentCalls.Add((_callStem, DateTime.UtcNow));
            if (_recentCalls.Count > 10) _recentCalls.RemoveAt(0);
        }
        Log($"call started: {(_callStem == null ? "could not start listening" : "listening")}");
        ApplyCallInfo(freshOnly: true);
    }

    /// <summary>
    /// A call start comes from the browser in the background, so Windows refuses to give this window
    /// the foreground (it opened behind Zoom and the browser). Being on top for a moment is allowed:
    /// the window comes above the others without taking the keyboard away from the agent.
    /// </summary>
    private void BringAboveOtherWindows()
    {
        Topmost = true;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => { timer.Stop(); Topmost = false; };
        timer.Start();
    }

    // The transcript of the latest call: agent and customer names apply to it, also after the call ends
    // (an outbound call's number arrives when it ends).
    private string? _callStem;
    private int _callsOnRecording;
    private bool OwnsCurrentCallTranscript => _callStem != null && _recorder.State != Recorder.RecState.Idle &&
        string.Equals(Path.ChangeExtension(_recorder.Output, null), _callStem, StringComparison.OrdinalIgnoreCase);
    // Call transcripts of this run with their start time. Names carry their call's start (Zoom ringing /
    // answer time) and go to the transcript that started closest to it: an outbound call's names arrive
    // when it ends, possibly after the next call already started; an inbound call's can arrive just
    // before its own call start (then the call start applies them).
    private readonly List<(string Stem, DateTime StartedUtc)> _recentCalls = new();
    private static readonly TimeSpan CallMatchWindow = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Names the latest call transcript's speakers from %LOCALAPPDATA%\RSP-Audio-Recorder\call-info.json,
    /// written by the launcher (actions call-start / call-info): {"agent","customer","number","writtenAt"}.
    /// freshOnly: at a call start, ignore a file left over from an earlier call.
    /// </summary>
    public void ApplyCallInfo(bool freshOnly = false)
    {
        if (_recentCalls.Count == 0) return;
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RSP-Audio-Recorder", "call-info.json");
            if (!File.Exists(path)) return;
            if (freshOnly && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromSeconds(30)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            string Field(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
            string agent = Field("agent"), customer = Field("customer"), number = Field("number");
            // Without a call time (the agent's name sent with a call start): the latest call.
            string? stem = _recentCalls[^1].Stem;
            if (DateTime.TryParse(Field("callTime"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var callTime))
            {
                var closest = _recentCalls.OrderBy(c => (c.StartedUtc - callTime).Duration()).First();
                stem = (closest.StartedUtc - callTime).Duration() <= CallMatchWindow ? closest.Stem : null;
                if (stem == null) { Log("call info: no call transcript started at that time, not applied"); return; }
            }
            var names = new Dictionary<string, string>
            {
                [Sources.Mic] = agent,
                [Sources.Pc] = customer.Length > 0 ? customer : number,
                ["pcDetail"] = number,
            };
            var session = _sessions.FirstOrDefault(x => string.Equals(x.Stem, stem, StringComparison.OrdinalIgnoreCase))
                          ?? new Session(stem + ".transcript.jsonl");
            if (agent.Length > 0 && agent != AppSettings.LastAgentName) AppSettings.LastAgentName = agent;
            if (!session.SaveSpeakers(names)) return;
            Log($"call info: agent={(agent.Length > 0 ? "yes" : "no")} customer={(customer.Length > 0 ? "name" : number.Length > 0 ? "number" : "no")}");
            if (_current != null && string.Equals(_current.Stem, stem, StringComparison.OrdinalIgnoreCase)) Render(full: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
    }

    public async void CallEnded()
    {
        if (_stopping || !OwnsCurrentCallTranscript || _callsOnRecording == 0) return;
        if (--_callsOnRecording > 0) return;
        await StopTranscriptAsync();
    }

    private void Close_Click(object sender, RoutedEventArgs e) { PauseAudio(); Hide(); }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HandleTranscriptFindKey(e)) return;
        bool typing = Keyboard.FocusedElement is TextBoxBase && Keyboard.FocusedElement != Doc;
        if (e.Key == Key.Escape)
        {
            if (_renaming) EndRename(save: false);
            else if (typing && SearchBox.Text.Length > 0) SearchBox.Text = "";
            else if (_narrow && _overlayOpen) SetOverlay(false);
            else if (_notesOverlayVisible) InsightsToggle_Click(this, e);
            else { PauseAudio(); Hide(); }
            e.Handled = true;
        }
        else if (e.Key == Key.B && Keyboard.Modifiers == ModifierKeys.Control) { SidebarToggle_Click(this, e); e.Handled = true; }
        else if (e.Key == Key.F2 && !_renaming) { BeginRename(); e.Handled = true; }
        else if (!typing && e.Key == Key.Space) { Main_Click(this, e); e.Handled = true; }
    }

    // ================================================================== history sidebar

    // Wide windows dock the history beside the transcript (shown or hidden, remembered).
    // Narrow windows, the main way the app is used, give the transcript the full width
    // and open the history as a panel floating over it.
    private const double NarrowBelow = 760;
    private bool _narrow, _overlayOpen;

    private void SidebarToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_narrow) { SetOverlay(!_overlayOpen); return; }
        ApplyHistory(!_showHistory);
        AppSettings.ShowHistory = _showHistory;
    }

    private void ApplyHistory(bool show)
    {
        _showHistory = show;
        LayoutHistory();
    }

    private void SetOverlay(bool open)
    {
        _overlayOpen = open;
        LayoutHistory();
        if (open) SessionList.Focus();
    }

    private void LayoutHistory()
    {
        bool overlay = _narrow;
        bool visible = overlay ? _overlayOpen : _showHistory;
        SidebarColumn.Width = new GridLength(!overlay && visible ? SidebarWidth : 0);
        Grid.SetColumnSpan(Sidebar, overlay ? 2 : 1);
        Sidebar.Width = overlay ? Math.Min(SidebarWidth, Math.Max(200, ActualWidth - 56)) : double.NaN;
        Sidebar.HorizontalAlignment = overlay ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        Panel.SetZIndex(Sidebar, overlay ? 10 : 0);
        Sidebar.Effect = overlay ? new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = 0.18 } : null;
        Sidebar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Scrim.Visibility = overlay && visible ? Visibility.Visible : Visibility.Collapsed;
        SidebarToggle.ToolTip = visible ? "Hide history (Ctrl+B)" : "Show history (Ctrl+B)";
        LayoutLiveNotes();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = ActualWidth < NarrowBelow;
        StatusText.Visibility = ActualWidth < 600 ? Visibility.Collapsed : Visibility.Visible;
        if (narrow != _narrow) { _narrow = narrow; _overlayOpen = false; }
        LayoutHistory();
        // Remember the size for next time (not while maximized or before the startup size is set).
        if (_sizeReady && WindowState == WindowState.Normal && ActualWidth > 0 && ActualHeight > 0)
        {
            AppSettings.WindowWidth = (int)Math.Round(ActualWidth);
            AppSettings.WindowHeight = (int)Math.Round(ActualHeight);
        }
    }

    private bool _sizeReady;

    private void Scrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => SetOverlay(false);

    // ================================================================== start / stop

    private void Main_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder.State == Recorder.RecState.Idle) StartTranscript();
        else _ = StopTranscriptAsync();
    }

    private void StartTranscript()
    {
        var error = _recorder.Start(AppSettings.SaveAudio);
        if (error != null) { SetMessage(error); return; }
        _notesRequest?.Cancel();
        _notesRequest = null;
        _notesSession = null;
        Select(null);
        SetMessage(_recorder.TranscriberRunning
            ? ""
            : "Windows speech recognition could not start. Check the Transcriber installation.");
        _follow = true;
        if (_recorder.Output is { } output) _finishing.Add(Path.ChangeExtension(output, null));
        Rescan();
    }

    // Transcripts started in this run, until the transcriber has finished them.
    private readonly HashSet<string> _finishing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The history keeps this many transcripts; older ones go to the Recycle Bin.</summary>
    private static readonly TimeSpan TranscriptRetention = TimeSpan.FromDays(30);

    /// <summary>
    /// Recycles recordings outside the rolling retention window after they finish.
    /// </summary>
    private void TrimHistory()
    {
        var cutoff = DateTime.UtcNow - TranscriptRetention;
        var old = _sessions.Where(s => s.Started.ToUniversalTime() < cutoff &&
            !s.IsLive && !_finishing.Contains(s.Stem)).ToList();
        if (old.Count == 0) return;
        if (_loadedAudio != null && old.Any(s => string.Equals(s.WavPath, _loadedAudio, StringComparison.OrdinalIgnoreCase))) CloseAudio();
        var files = old.SelectMany(s => s.Files).ToList();
        if (files.Count > 0) Native.MoveToRecycleBin(files);
        foreach (var s in old.Where(s => !File.Exists(s.JsonlPath)))
        {
            Log($"30-day history retention: recycled {Path.GetFileName(s.Stem)}");
            _byPath.Remove(s.JsonlPath);
            _sessions.Remove(s);
            if (s == _current) Select(null);
        }
    }

    /// <summary>
    /// A transcript that finished without any speech isn't kept: its files go to the Recycle
    /// Bin and it leaves the history. (One emptied with Clear transcript is kept.)
    /// </summary>
    private void DiscardSilentTranscripts()
    {
        foreach (var s in _sessions.Where(s => _finishing.Contains(s.Stem) && s.Done).ToList())
        {
            _finishing.Remove(s.Stem);
            if (s.Segments.Count > 0 || s.Error != null || s.Cleared) continue;
            if (_loadedAudio != null && string.Equals(_loadedAudio, s.WavPath, StringComparison.OrdinalIgnoreCase)) CloseAudio();
            var files = s.Files.ToList();
            if (files.Count > 0) Native.MoveToRecycleBin(files);
            if (File.Exists(s.JsonlPath)) continue;   // couldn't remove it: leave it in the history
            Log($"no speech: discarded {Path.GetFileName(s.Stem)}");
            _byPath.Remove(s.JsonlPath);
            _sessions.Remove(s);
            if (s == _current) Select(null);
        }
    }

    /// <summary>Transcripts (and their audio) end automatically at this length.</summary>
    private static readonly TimeSpan MaxDuration = TimeSpan.FromHours(1);
    private static readonly TimeSpan LimitWarning = TimeSpan.FromMinutes(5);

    // A stop in progress. (Not MainButton.IsEnabled: an open dialog, like Settings, disables the whole
    // window, and a call's end was then skipped while the recording ran on into the next call.)
    private bool _stopping;

    private async Task StopTranscriptAsync(bool limitReached = false)
    {
        if (_recorder.State == Recorder.RecState.Idle || _stopping) return;
        _callStem = null;
        _callsOnRecording = 0;
        _stopping = true;
        MainButton.IsEnabled = false;
        SetMessage("Saving…");
        string? saved;
        try { saved = await _recorder.StopAsync(); }
        finally { _stopping = false; MainButton.IsEnabled = true; }
        // Saving is the normal outcome, so it isn't announced; only the time limit is.
        SetMessage(limitReached ? "Stopped at the 1-hour limit" : "");
        if (limitReached) Log($"transcript stopped at the {Session.FormatDuration(MaxDuration.TotalSeconds)} limit: {saved}");
        Rescan();
        if (_current != null) { _current.Refresh(); Render(full: true); }
        else UpdateHeader();
    }

    private void Gear_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsWindow { Owner = this };
        bool? ok = dlg.ShowDialog();
        if (dlg.QuitRequested) QuitApp();
        else if (ok == true) UpdateRecorderUi();
    }

    private void SetMessage(string text)
    {
        _message = text;
        UpdateRecorderUi();
    }

    private void UpdateRecorderUi()
    {
        bool running = _recorder.State != Recorder.RecState.Idle;
        StartGlyph.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        StopGlyph.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        MainLabel.Text = running ? "Stop" : "Start";
        MainTimer.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        MainTimer.Text = Session.FormatDuration(_recorder.Elapsed.TotalSeconds);
        MainButton.Background = running ? LiveBrush : AccentBrush;
        MainButton.Tag = running ? LiveHoverBrush : AccentHoverBrush;
        MainButton.ToolTip = (running ? "Stop and save (Space)" : "Start transcribing (Space) · ends automatically after 1 hour") +
                             (_message.Length > 0 ? "\n" + _message : "");
        StatusText.Text = _message;
    }

    private void UiTick()
    {
        if (!_stopping && _recorder.ExitedUnexpectedly(out int code))
            SetMessage(code == 0 ? "" : "Stopped unexpectedly");
        // The 1-hour limit applies whether or not the window is open.
        if (_recorder.State != Recorder.RecState.Idle && !_stopping)
        {
            var elapsed = _recorder.Elapsed;
            if (elapsed >= MaxDuration) _ = StopTranscriptAsync(limitReached: true);
            else if (elapsed >= MaxDuration - LimitWarning)
            {
                var left = Session.FormatDuration(Math.Ceiling((MaxDuration - elapsed).TotalSeconds));
                if (_message != "Ends in " + left) SetMessage("Ends in " + left);
            }
        }
        if (!IsVisible) return;
        if (_recorder.State != Recorder.RecState.Idle) UpdateRecorderUi();
        if (_loadedAudio != null) UpdatePlayer();
    }

    // ================================================================== transcripts: data

    private void Rescan()
    {
        var found = new HashSet<string>(TranscriptStore.Scan(), StringComparer.OrdinalIgnoreCase);
        foreach (var path in found.Where(p => !_byPath.ContainsKey(p)))
        {
            var s = new Session(path);
            s.Refresh();
            _byPath[path] = s;
            _sessions.Add(s);
        }
        foreach (var gone in _byPath.Keys.Where(p => !found.Contains(p)).ToList())
        {
            var s = _byPath[gone];
            _byPath.Remove(gone);
            _sessions.Remove(s);
            ForgetLiveNotes(s);
            if (_notesSession == s) _notesSession = null;
            if (s == _current) Select(null);
        }
        foreach (var s in _sessions.Where(s => !s.Done && s != _current))
            s.Refresh();
        // FastTick refreshes the visible transcript. Keep reading it in the background for live notes.
        if (_current != null && !_current.Done && (!IsVisible || _finishing.Contains(_current.Stem)))
        {
            bool changed = _current.Refresh();
            if (changed && IsVisible) Render(full: false);
        }
        if (_current?.Done == true && _current.RefreshDiarization())
            Render(full: true, preserveScroll: true);
        DiscardSilentTranscripts();
        TrimHistory();

        if (_follow && _recorder.Output is { } output &&
            _byPath.TryGetValue(Path.ChangeExtension(output, ".transcript.jsonl"), out var recording) &&
            recording != _current)
            Select(recording);
        UpdateEmptyStates();
        UpdateLiveNotes();
    }

    private void FastTick()
    {
        if (_current == null || !IsVisible || Doc.IsMouseCaptureWithin) return;
        if (_current.Done && !_current.IsLive && _partials.Count == 0) return;
        if (_current.Refresh())
        {
            Render(full: false);
            UpdateLiveNotes();
        }
    }

    private bool Matches(Session s) =>
        _query.Length == 0 || s.FullText.Contains(_query, StringComparison.CurrentCultureIgnoreCase)
                           || s.Title.Contains(_query, StringComparison.CurrentCultureIgnoreCase)
                           || s.DateTitle.Contains(_query, StringComparison.CurrentCultureIgnoreCase);

    private void Select(Session? s)
    {
        _selecting = true;
        SessionList.SelectedItem = s;
        _selecting = false;
        if (s != null) SessionList.ScrollIntoView(s);
        Open(s);
    }

    private void SessionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_selecting) return;
        var s = SessionList.SelectedItem as Session;
        // Choosing an older transcript stops auto-following; choosing the live one resumes it.
        _follow = s?.IsLive == true;
        Open(s);
        if (_narrow && _overlayOpen && s != null && Mouse.RightButton != MouseButtonState.Pressed) SetOverlay(false);
    }

    private void Open(Session? s)
    {
        if (s == _current && s != null) return;
        if (_renaming) EndRename(save: true);
        // Another conversation (a new call, a new recording or another transcript): its suggestion is gone.
        if (!string.Equals(_current?.Stem, s?.Stem, StringComparison.OrdinalIgnoreCase)) ClearSuggestion();
        _current = s;
        s?.Refresh();
        LayoutLiveNotes();
        ShowLiveNotes();
        Render(full: true);
    }

    // ================================================================== transcripts: rendering

    private void Render(bool full, bool preserveScroll = false)
    {
        var s = _current;
        UpdateHeader();
        if (s == null)
        {
            Doc.Document.Blocks.Clear();
            ResetRenderState();
            CloseTranscriptFind();
            return;
        }

        // Lines from the two sources are committed independently, so one can arrive
        // that belongs before text already shown: then redraw in time order.
        var pending = s.Segments.Skip(_rendered).OrderBy(g => g.Start).ToList();
        if (_highlightedPartials) full = true;
        if (s.DiarizationRevision != _renderedDiarizationRevision) full = true;
        _renderedDiarizationRevision = s.DiarizationRevision;
        if (!full && pending.Count > 0 && pending[0].Start < _lastRenderedStart) full = true;
        // A Clear dropped lines already shown.
        if (!full && s.Segments.Count < _rendered) full = true;
        // A pending line (still "now") that began before lines already shown belongs above them, e.g. the
        // agent's reply while the customer kept talking: redraw everything in time order.
        var latestStart = pending.Count > 0 ? Math.Max(_lastRenderedStart, pending[^1].Start) : _lastRenderedStart;
        if (!full && s.IsLive && s.PartialStarts.Any(p => s.Partials.TryGetValue(p.Key, out var t) && t.Length > 0
                                                       && p.Value < latestStart)) full = true;

        bool atBottom = IsAtBottom() || (full && !preserveScroll && s.IsLive);
        double offset = Doc.VerticalOffset;
        if (full)
        {
            Doc.Document.Blocks.Clear();
            ResetRenderState();
            pending = s.Segments.OrderBy(g => g.Start).ToList();
        }

        RemovePartials();
        // Pending lines with a start time take their place among the final lines (full redraw only;
        // otherwise they all come after the newest line). The rest go at the end, as before.
        var timedPartials = full && s.IsLive && s.Parts.Count == 0
            ? s.Partials.Where(p => p.Value.Length > 0 && Sources.IsKnown(p.Key) && s.PartialStarts.ContainsKey(p.Key))
                        .Select(p => (Source: (string?)p.Key, Text: p.Value, Start: s.PartialStarts[p.Key])).OrderBy(p => p.Start).ToList()
            : new List<(string? Source, string Text, double Start)>();
        foreach (var seg in pending)
        {
            while (timedPartials.Count > 0 && timedPartials[0].Start < seg.Start)
            {
                AddPartial(timedPartials[0].Source, timedPartials[0].Text);
                timedPartials.RemoveAt(0);
            }
            AddSegment(seg);
            _lastRenderedStart = Math.Max(_lastRenderedStart, seg.Start);
        }
        _rendered = s.Segments.Count;
        foreach (var (source, text, _) in timedPartials) AddPartial(source, text);
        if (s.IsLive) AddPartials(s, skip: timedPartials.Count > 0 || full ? s.PartialStarts.Keys.ToHashSet() : null);

        // No text yet: show the status line, rewritten each time so "Loading the speech
        // model…" gives way to "Listening…" once the model is ready.
        if (!_hasBubbles)
        {
            Doc.Document.Blocks.Clear();
            Doc.Document.Blocks.Add(new Paragraph(new Run(EmptyDocText(s))) { Foreground = MutedBrush, Margin = new Thickness(0) });
        }

        if (atBottom) Doc.ScrollToEnd();
        else if (full && !preserveScroll && _query.Length > 0) { Doc.ScrollToHome(); ScrollToFirstHit(); }
        else if (full) Doc.ScrollToVerticalOffset(offset);
        RefreshTranscriptFind();
        UpdateJumpLive();
    }

    private static string EmptyDocText(Session s)
    {
        if (s.Error != null) return "Transcription failed: " + s.Error;
        if (s.IsLive) return s.LiveStatus == "loading" ? "Loading the speech model…" : "Listening…";
        return "No speech was detected.";
    }

    private void ResetRenderState()
    {
        _rendered = 0;
        _lastRenderedStart = 0;
        _lastPara = null;
        _lastParaSource = null;
        _lastParaIsPartial = false;
        _lastFinalPara = null;
        _lastFinalSource = null;
        _lastPcSpeaker = 0;
        _lastFinalParagraphLength = 0;
        _highlightedPartials = false;
        _partials.Clear();
        _hasBubbles = false;
    }

    private bool _hasBubbles;

    private void FitBubbles()
    {
        double page = Math.Max(240, Doc.ActualWidth - Doc.Padding.Left - Doc.Padding.Right - 14);
        Doc.Document.PageWidth = page;
        double maxBubble = Math.Round(page * 0.78);
        foreach (var paragraph in Doc.Document.Blocks.OfType<Paragraph>())
            if (paragraph.Background != null)
                paragraph.Margin = TranscriptParagraphMargin(paragraph.TextAlignment, page - maxBubble);
    }

    private void EnsureDoc()
    {
        if (_hasBubbles && Doc.Document.Blocks.Count > 0) return;
        Doc.Document.Blocks.Clear();
        _hasBubbles = true;
    }

    private static Thickness TranscriptParagraphMargin(TextAlignment alignment, double inset) =>
        alignment == TextAlignment.Right ? new Thickness(inset, 0, 0, 6) : new Thickness(0, 0, inset, 6);

    private Paragraph NewRow(string? source, double? seekTo = null, int speaker = 0)
    {
        var paragraph = new Paragraph
        {
            TextAlignment = source == Sources.Mic ? TextAlignment.Right : TextAlignment.Left,
            Background = source switch
            {
                Sources.Pc when speaker > 0 => PcSpeakerBrushes[(speaker - 1) % PcSpeakerBrushes.Length],
                Sources.Pc => PcSoftBrush,
                Sources.Mic => MicSoftBrush,
                _ => GreySoftBrush,
            },
            Padding = new Thickness(12, 7, 12, 8),
        };
        if (seekTo is double start && _loadedAudio != null)
        {
            var play = new Button
            {
                Style = (Style)FindResource("ToolButton"),
                Width = 20,
                Height = 18,
                Margin = new Thickness(0, 0, 5, 0),
                Content = "",
                FontSize = 11,
                ToolTip = "Play from here",
            };
            System.Windows.Automation.AutomationProperties.SetName(play, "Play from here");
            play.Click += (_, _) => PlayFrom(start);
            paragraph.Inlines.Add(new InlineUIContainer(play) { BaselineAlignment = BaselineAlignment.Center });
        }

        double page = Math.Max(240, Doc.ActualWidth - Doc.Padding.Left - Doc.Padding.Right - 14);
        paragraph.Margin = TranscriptParagraphMargin(paragraph.TextAlignment, page - Math.Round(page * 0.78));
        EnsureDoc();
        Doc.Document.Blocks.Add(paragraph);
        return paragraph;
    }

    private void AddSegment(Segment seg)
    {
        const int MaxGroupedCharacters = 360;
        int speaker = _current?.PcSpeaker(seg) ?? 0;
        if (_lastPara != null && seg.Source == _lastParaSource && speaker == _lastPcSpeaker && !_lastParaIsPartial &&
            _lastFinalParagraphLength + seg.Text.Length <= MaxGroupedCharacters)
        {
            AddText(_lastPara, " " + seg.Text);
            _lastFinalParagraphLength += seg.Text.Length + 1;
            return;
        }
        var p = NewRow(seg.Source, seg.Start, speaker);
        if (speaker > 0)
        {
            p.Inlines.Add(new Run(Session.PcSpeakerLabel(speaker)) { FontWeight = FontWeights.SemiBold, FontSize = 12 });
            p.Inlines.Add(new LineBreak());
        }
        AddText(p, seg.Text);
        _lastPara = p;
        _lastParaSource = seg.Source;
        _lastParaIsPartial = false;
        _lastFinalPara = p;
        _lastFinalSource = seg.Source;
        _lastPcSpeaker = speaker;
        _lastFinalParagraphLength = seg.Text.Length;
    }

    // The last block of final lines; pending rows come and go on every refresh.
    private Paragraph? _lastFinalPara;
    private string? _lastFinalSource;

    // The last block is another speaker's pending line placed in time order: the next final line
    // starts a new block even if it is the same speaker as the block before.
    private bool _lastParaIsPartial;

    private void AddText(Paragraph p, string text) => AddTranscriptInlines(p.Inlines, text);

    private void AddTranscriptInlines(InlineCollection inlines, string text)
    {
        IEnumerable<string> confirmed = _current != null && _notes.TryGetValue(_current, out var state) ? state.Parts : [];
        int start = 0;
        foreach (var part in PartNumbersInText.Find(text, confirmed))
        {
            AddSearchableText(inlines, text[start..part.Start]);
            var link = new Hyperlink
            {
                NavigateUri = PartNumbersInText.SearchUri(part.Code),
                ToolTip = $"Search RSP Supply for {part.Code}",
                Foreground = AccentBrush,
                TextDecorations = TextDecorations.Underline,
            };
            AddSearchableText(link.Inlines, text.Substring(part.Start, part.Length));
            link.RequestNavigate += (_, args) => { args.Handled = true; OpenPartSearch(part.Code); };
            inlines.Add(link);
            start = part.Start + part.Length;
        }
        AddSearchableText(inlines, text[start..]);
    }

    private void AddSearchableText(InlineCollection inlines, string text)
    {
        if (text.Length == 0) return;
        if (_query.Length == 0) { inlines.Add(new Run(text)); return; }
        int i = 0;
        while (i < text.Length)
        {
            int hit = text.IndexOf(_query, i, StringComparison.CurrentCultureIgnoreCase);
            if (hit < 0) { inlines.Add(new Run(text[i..])); break; }
            if (hit > i) inlines.Add(new Run(text[i..hit]));
            inlines.Add(new Run(text.Substring(hit, _query.Length)) { Background = HighlightBrush, Tag = "hit" });
            i = hit + _query.Length;
        }
    }

    /// <summary>The words still being worked out, in grey: one live line per source.
    /// skip: sources already placed in time order by Render.</summary>
    private void AddPartials(Session s, HashSet<string>? skip = null)
    {
        var pieces = s.Parts.Count > 0
            ? s.Parts
            : s.Partials.Where(p => skip == null || !skip.Contains(p.Key))
                        .OrderBy(p => s.PartialStarts.TryGetValue(p.Key, out var st) ? st : double.MaxValue)
                        .ThenBy(p => p.Key == Sources.Pc ? 0 : 1)
                        .Select(p => (Sources.IsKnown(p.Key) ? p.Key : null, p.Value)).ToList();
        foreach (var (source, text) in pieces) AddPartial(source, text);
    }

    private void AddPartial(string? source, string text)
    {
        if (text.Length == 0) return;
        var preview = new Span { Foreground = MutedBrush };
        if (_lastPara != null && _lastParaSource == source && (source != Sources.Pc || _lastPcSpeaker == 0))
        {
            AddTranscriptInlines(preview.Inlines, " " + text);
            _lastPara.Inlines.Add(preview);
            _partials.Add((_lastPara, preview, null));
        }
        else
        {
            var p = NewRow(source);
            AddTranscriptInlines(preview.Inlines, text);
            p.Inlines.Add(preview);
            _partials.Add((p, preview, p));
            _lastPara = p;
            _lastParaSource = source;
            _lastParaIsPartial = true;
        }
    }

    private void RemovePartials()
    {
        foreach (var (host, inline, ownBlock) in _partials)
        {
            if (ownBlock != null) Doc.Document.Blocks.Remove(ownBlock);
            else host.Inlines.Remove(inline);
        }
        _partials.Clear();
        _lastPara = _lastFinalPara;
        _lastParaSource = _lastFinalSource;
        _lastParaIsPartial = false;
        if (_hasBubbles && Doc.Document.Blocks.Count == 0)
        {
            Doc.Document.Blocks.Clear();
            _hasBubbles = false;
        }
    }

    private void UpdateHeader()
    {
        var s = _current;
        bool has = s != null;
        // Nothing selected: a blank page, with a welcome note only before the first transcript.
        MainEmpty.Visibility = has || _sessions.Count > 0 || _recorder.State != Recorder.RecState.Idle
            ? Visibility.Collapsed : Visibility.Visible;
        Doc.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        Header.Visibility = has ? Visibility.Visible : Visibility.Hidden;
        LoadAudio(s);
        if (s == null) { JumpLive.Visibility = Visibility.Collapsed; return; }

        if (!_renaming) TitleText.Text = s.Title;
        SubtitleText.Text = s.CustomTitle == null ? "" : s.DateTitle;
        SubtitleText.Visibility = s.CustomTitle == null ? Visibility.Collapsed : Visibility.Visible;

        // No status pills (Live, Finishing): only a failure gets a label.
        if (!s.IsLive && s.Error != null) SetChip("Transcription failed", LiveBrush, GreySoftBrush);
        else StatusChip.Visibility = Visibility.Collapsed;

        CopyButton.IsEnabled = s.Segments.Count > 0;
    }

    private void SetChip(string text, Brush fg, Brush bg)
    {
        StatusChip.Visibility = Visibility.Visible;
        StatusChip.Background = bg;
        ChipDot.Fill = fg;
        ChipText.Foreground = fg;
        ChipText.Text = text;
    }

    private bool IsAtBottom() => Doc.VerticalOffset + Doc.ViewportHeight >= Doc.ExtentHeight - 40;

    private void UpdateJumpLive() =>
        JumpLive.Visibility = _current?.IsLive == true && !IsAtBottom() ? Visibility.Visible : Visibility.Collapsed;

    private void Doc_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateJumpLive();

    private void JumpLive_Click(object sender, RoutedEventArgs e)
    {
        Doc.ScrollToEnd();
        _follow = true;
    }

    private void ScrollToFirstHit()
    {
        var first = Doc.Document.Blocks.OfType<Paragraph>().FirstOrDefault(p => HasSearchHit(p.Inlines));
        if (first != null) Dispatcher.BeginInvoke(() => first.BringIntoView(), DispatcherPriority.Loaded);
    }

    private static bool HasSearchHit(InlineCollection inlines) =>
        inlines.Any(inline => Equals(inline.Tag, "hit") || inline is Span span && HasSearchHit(span.Inlines));

    private void UpdateEmptyStates()
    {
        HistoryCount.Text = _sessions.Count > 0 ? _sessions.Count.ToString(CultureInfo.CurrentCulture) : "";
        if (_sessions.Count == 0)
        {
            SidebarEmpty.Text = "Your transcripts appear here.";
            SidebarEmpty.Visibility = Visibility.Visible;
        }
        else if (_query.Length > 0 && _view.Count == 0)
        {
            SidebarEmpty.Text = $"No transcripts mention “{_query}”.";
            SidebarEmpty.Visibility = Visibility.Visible;
        }
        else SidebarEmpty.Visibility = Visibility.Collapsed;
    }

    // ================================================================== rename

    private void Rename_Click(object sender, RoutedEventArgs e) => BeginRename();

    private void TitleText_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => BeginRename();

    private void SessionList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(SessionList, (DependencyObject)e.OriginalSource) is ListBoxItem) BeginRename();
    }

    private void BeginRename()
    {
        if (_current == null || _renaming) return;
        if (_narrow && _overlayOpen) SetOverlay(false);   // the title is under the floating history
        _renaming = true;
        TitleEdit.Text = _current.Title;
        TitleText.Visibility = Visibility.Hidden;
        RenameButton.Visibility = Visibility.Collapsed;
        TitleEdit.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(() => { TitleEdit.Focus(); TitleEdit.SelectAll(); }, DispatcherPriority.Input);
    }

    private void EndRename(bool save)
    {
        if (!_renaming) return;
        _renaming = false;
        if (save && _current != null && !_current.SetTitle(TitleEdit.Text))
            MessageBox.Show(this, "The name could not be saved. Try again in a moment.", "Rename",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
        TitleEdit.Visibility = Visibility.Collapsed;
        TitleText.Visibility = Visibility.Visible;
        RenameButton.Visibility = Visibility.Visible;
        UpdateHeader();
        _view.Refresh();   // the card name and search matches may have changed
        _selecting = true;
        SessionList.SelectedItem = _current;
        _selecting = false;
    }

    private void TitleEdit_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { EndRename(save: true); e.Handled = true; }
    }

    private void TitleEdit_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => EndRename(save: true);

    // ================================================================== search

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _query = SearchBox.Text.Trim();
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = SearchBox.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var keep = _current;
        _selecting = true;
        _view.Refresh();
        _selecting = false;
        if (keep != null && !Matches(keep))
            Select(_view.Cast<Session>().FirstOrDefault());
        else
        {
            _selecting = true;
            SessionList.SelectedItem = keep;
            _selecting = false;
            Render(full: true);
        }
        UpdateEmptyStates();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    // ================================================================== player

    private void LoadAudio(Session? s)
    {
        string? wav = s != null && !s.IsLive && File.Exists(s.WavPath) ? s.WavPath : null;
        PlayerBar.Visibility = wav != null ? Visibility.Visible : Visibility.Collapsed;
        if (string.Equals(wav, _loadedAudio, StringComparison.OrdinalIgnoreCase)) return;
        CloseAudio();
        if (wav == null) return;
        _loadedAudio = wav;
        _player.Open(new Uri(wav));
        PlayerBar.Visibility = Visibility.Visible;
        UpdatePlayer();
    }

    /// <summary>Releases the file (needed before it can be deleted).</summary>
    private void CloseAudio()
    {
        _player.Stop();
        _player.Close();
        _loadedAudio = null;
        SetPlaying(false);
        _seekFromCode = true;
        Seek.Value = 0;
        _seekFromCode = false;
        PlayerPosition.Text = PlayerLength.Text = "0:00";
    }

    private void PauseAudio()
    {
        if (!_playing) return;
        _player.Pause();
        SetPlaying(false);
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_loadedAudio == null) return;
        if (_playing) { _player.Pause(); SetPlaying(false); }
        else { _player.Play(); SetPlaying(true); }
    }

    private void PlayFrom(double seconds)
    {
        if (_loadedAudio == null) return;
        _player.Position = TimeSpan.FromSeconds(Math.Max(0, seconds - 0.3));
        _player.Play();
        SetPlaying(true);
        UpdatePlayer();
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        PlayPauseButton.Content = playing ? "" : "";
        PlayPauseButton.ToolTip = playing ? "Pause" : "Play";
    }

    private void UpdatePlayer()
    {
        if (_loadedAudio == null) return;
        double length = _player.NaturalDuration.HasTimeSpan ? _player.NaturalDuration.TimeSpan.TotalSeconds : 0;
        double pos = _player.Position.TotalSeconds;
        PlayerLength.Text = Clock(length);
        if (_seekDragging) { PlayerPosition.Text = Clock(Seek.Value); return; }
        PlayerPosition.Text = Clock(pos);
        _seekFromCode = true;
        Seek.Maximum = Math.Max(1, length);
        Seek.Value = Math.Min(pos, Seek.Maximum);
        _seekFromCode = false;
    }

    private static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    private void Seek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_seekFromCode || _loadedAudio == null) return;
        if (_seekDragging) { PlayerPosition.Text = Clock(e.NewValue); return; }
        _player.Position = TimeSpan.FromSeconds(e.NewValue);   // clicked on the track
    }

    private void Seek_DragStarted(object sender, DragStartedEventArgs e) => _seekDragging = true;

    private void Seek_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _seekDragging = false;
        if (_loadedAudio != null) _player.Position = TimeSpan.FromSeconds(Seek.Value);
    }

    // ================================================================== transcript actions

    private static string PlainText(Session s)
    {
        var sb = new StringBuilder();
        sb.AppendLine(s.Title);
        if (s.CustomTitle != null) sb.AppendLine(s.DateTitle);
        sb.AppendLine();
        string? source = null;
        int speaker = 0;
        double paraStart = -1;
        var para = new StringBuilder();
        void Flush()
        {
            if (para.Length == 0) return;
            sb.Append('[').Append(Session.FormatTime(paraStart)).Append("] ");
            var label = speaker > 0 ? Session.PcSpeakerLabel(speaker) : s.LabelFor(source);
            var detail = speaker > 0 ? "" : s.DetailFor(source);
            if (detail.Length > 0 && detail != label) label = $"{label} ({detail})";
            if (label.Length > 0) sb.Append(label).Append(": ");
            sb.AppendLine(para.ToString().Trim());
            sb.AppendLine();
            para.Clear();
        }
        foreach (var seg in s.Segments.OrderBy(g => g.Start))
        {
            int nextSpeaker = s.PcSpeaker(seg);
            if (para.Length == 0 || seg.Source != source || nextSpeaker != speaker)
            {
                Flush();
                paraStart = seg.Start;
                source = seg.Source;
                speaker = nextSpeaker;
            }
            para.Append(seg.Text).Append(' ');
        }
        Flush();
        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        try { Clipboard.SetText(PlainText(_current)); }
        catch (COMException) { return; }  // clipboard busy
        CopyButton.Content = "";
        CopyButton.ToolTip = "Copied";
        await Task.Delay(1500);
        CopyButton.Content = "";
        CopyButton.ToolTip = "Copy transcript";
    }

    // ================================================================== clear / delete

    /// <summary>Right-click picks the transcript under the mouse before the menu opens.</summary>
    private void SessionList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = ItemsControl.ContainerFromElement(SessionList, (DependencyObject)e.OriginalSource) as ListBoxItem;
        if (item != null) item.IsSelected = true;
    }

    private void SessionMenu_Opened(object sender, RoutedEventArgs e)
    {
        MenuRename.IsEnabled = _current != null;
        MenuClear.IsEnabled = _current is { Segments.Count: > 0 };
        MenuDelete.IsEnabled = _current is { IsLive: false };
        MenuDeleteAll.IsEnabled = _sessions.Any(s => !s.IsLive);
    }

    private void ClearTranscript_Click(object sender, RoutedEventArgs e)
    {
        var s = _current;
        if (s == null || s.Segments.Count == 0) return;
        if (MessageBox.Show(this, $"Clear the text of “{s.Title}”?" +
                                  (File.Exists(s.WavPath) ? "\n\nThe audio recording is kept." : "") +
                                  (s.IsLive ? "\n\nNew speech keeps being transcribed." : ""),
                "Clear transcript", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        if (!s.ClearText())
        {
            MessageBox.Show(this, "The transcript file could not be changed. Try again in a moment.", "Clear transcript",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ForgetLiveNotes(s);
        Render(full: true);
    }

    private void DeleteSession_Click(object sender, RoutedEventArgs e)
    {
        var s = _current;
        if (s == null || s.IsLive) return;
        if (MessageBox.Show(this, $"Delete “{s.Title}” from the history?\n\n" +
                                  "Its transcript" + (File.Exists(s.WavPath) ? " and audio are" : " is") + " moved to the Recycle Bin.",
                "Delete", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        DeleteSessions(new[] { s });
    }

    private void DeleteAll_Click(object sender, RoutedEventArgs e)
    {
        var all = _sessions.Where(s => !s.IsLive).ToList();
        if (all.Count == 0) return;
        if (MessageBox.Show(this, $"Delete all {all.Count} transcripts from the history?\n\n" +
                                  "Their files are moved to the Recycle Bin." +
                                  (_sessions.Any(s => s.IsLive) ? " The transcript in progress is kept." : ""),
                "Delete all history", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        DeleteSessions(all);
    }

    private void DeleteSessions(IReadOnlyList<Session> sessions)
    {
        var files = sessions.SelectMany(s => s.Files).ToList();
        if (_loadedAudio != null && files.Contains(_loadedAudio, StringComparer.OrdinalIgnoreCase)) CloseAudio();
        if (files.Count > 0) Native.MoveToRecycleBin(files);
        var failed = sessions.Where(s => File.Exists(s.JsonlPath) || File.Exists(s.WavPath)).ToList();
        foreach (var s in sessions.Except(failed))
        {
            _byPath.Remove(s.JsonlPath);
            _sessions.Remove(s);
            if (s == _current) _current = null;
        }
        if (_current == null) Select(_view.Cast<Session>().FirstOrDefault());
        else UpdateHeader();
        UpdateEmptyStates();
        if (failed.Count > 0)
            MessageBox.Show(this, failed.Count == 1
                    ? "That transcript could not be deleted. Its audio may be open in another program."
                    : $"{failed.Count} transcripts could not be deleted. Their audio may be open in another program.",
                "Delete", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static Brush Frozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}
