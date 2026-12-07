using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace RSPAudioRecorder;

public partial class MainWindow
{
    private const int SegmentsPerNotesUpdate = 2;
    private static readonly Regex SummaryBold = new(@"\*\*([^*\r\n]+)\*\*");
    private readonly Dictionary<Session, NotesState> _notes = [];
    private Session? _notesSession;
    private CancellationTokenSource? _notesRequest;
    private bool? _notesPanelPreference;
    private bool _notesOverlayVisible;
    private string? _shownSummary;

    private sealed class NotesState
    {
        public LiveCallNotes? Result;
        public readonly HashSet<string> Parts = new(StringComparer.OrdinalIgnoreCase);
        public int SummarizedSegments;
        public string Status = "";
        public DateTimeOffset RetryAfter;
    }

    private void InsightsToggle_Click(object sender, RoutedEventArgs e)
    {
        _notesPanelPreference = InsightsPanel.Visibility != Visibility.Visible;
        if (_notesPanelPreference == true && _overlayOpen) SetOverlay(false);
        LayoutLiveNotes();
    }

    private void LayoutLiveNotes()
    {
        const double panelWidth = 290;
        double width = ActualWidth > 0 ? ActualWidth : Width;
        bool docked = width - SidebarColumn.Width.Value >= 590;
        bool visible = _current != null && (_notesPanelPreference ?? docked);
        _notesOverlayVisible = visible && !docked;
        InsightsToggle.Visibility = _current != null ? Visibility.Visible : Visibility.Collapsed;
        InsightsToggle.ToolTip = visible ? "Hide live notes" : "Show live notes";
        InsightsColumn.Width = new GridLength(visible && docked ? panelWidth : 0);
        Grid.SetColumn(InsightsPanel, docked ? 2 : 1);
        InsightsPanel.Width = docked ? double.NaN : Math.Min(panelWidth, Math.Max(240, width - 56));
        InsightsPanel.HorizontalAlignment = docked ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        Panel.SetZIndex(InsightsPanel, docked ? 0 : 8);
        InsightsPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowLiveNotes()
    {
        var state = _current == null ? null : _notes.GetValueOrDefault(_current);
        var notes = state?.Result;
        ShowSummary(notes?.Summary is { Length: > 0 } summary ? summary
            : _current?.Done == true ? "No summary for this recording."
            : state?.Status.Length > 0 || _current?.Segments.Count > 0 ? "No summary yet." : "Waiting for speech.");
        var actions = notes?.ActionItems ?? [];
        ActionItemsList.ItemsSource = actions;
        EmptyActionsText.Visibility = actions.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        InsightsStatus.Text = state?.Status ?? "";
        InsightsStatus.Visibility = InsightsStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowSummary(string markdown)
    {
        if (_shownSummary == markdown) return;
        _shownSummary = markdown;
        SummaryText.Children.Clear();
        foreach (string rawLine in markdown.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            bool isBullet = line.Length > 2 && line[0] is '-' or '*' or '+' && line[1] == ' ';
            if (isBullet) line = line[2..].TrimStart();

            var body = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 19 };
            int start = 0;
            foreach (Match bold in SummaryBold.Matches(line))
            {
                body.Inlines.Add(new Run(line[start..bold.Index]));
                body.Inlines.Add(new Bold(new Run(bold.Groups[1].Value)));
                start = bold.Index + bold.Length;
            }
            body.Inlines.Add(new Run(line[start..]));

            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
            if (isBullet)
                row.Children.Add(new TextBlock { Text = "•", Margin = new Thickness(0, 0, 7, 0), LineHeight = 19 });
            row.Children.Add(body);
            SummaryText.Children.Add(row);
        }
    }

    private void ForgetLiveNotes(Session session)
    {
        _notes.Remove(session);
        if (_notesSession == session)
        {
            _notesRequest?.Cancel();
            _notesRequest = null;
        }
        if (_current == session) ShowLiveNotes();
    }

    private void UpdateLiveNotes()
    {
        if (_quitting) return;
        if (_recorder.Output is { } wav && _byPath.TryGetValue(Path.ChangeExtension(wav, ".transcript.jsonl"), out var recording)
            && _notesSession != recording)
        {
            _notesRequest?.Cancel();
            _notesRequest = null;
            _notesSession = recording;
        }

        if (_notesSession is not { } session || _notesRequest != null) return;
        if (!_notes.TryGetValue(session, out var state)) _notes[session] = state = new NotesState();
        int completedSegments = session.Segments.Count;
        if ((!session.IsLive && !session.Done) || completedSegments - state.SummarizedSegments < SegmentsPerNotesUpdate)
            return;
        if (!ChatGptAccount.Instance.SignedIn)
        {
            const string hint = "Sign in to ChatGPT in Settings for live notes.";
            if (state.Status != hint)
            {
                state.Status = hint;
                if (_current == session) ShowLiveNotes();
            }
            return;
        }

        if (DateTimeOffset.UtcNow < state.RetryAfter) return;
        string agent = session.LabelFor(Sources.Mic);
        if (agent is "" or "Microphone") agent = AppSettings.ZoomAgentName;
        if (agent.Length == 0) agent = "Agent";
        // Keep finalized identifiers in the same form the caller sees in the transcript.
        string transcript = CallAssist.TranscriptText(session, includePending: false, decodeSpelling: false, microphoneName: agent);
        _ = RequestLiveNotesAsync(session, state, transcript, agent, completedSegments);
    }

    private async Task RequestLiveNotesAsync(Session session, NotesState state, string transcript, string agent, int completedSegments)
    {
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        _notesRequest = request;
        try
        {
            var result = await LiveCallNotes.UpdateAsync(transcript, agent, state.Result, request.Token);
            if (_notesRequest != request) return;
            state.Result = result;
            state.SummarizedSegments = completedSegments;
            state.Status = "";
            bool newParts = false;
            foreach (string part in result.PartNumbers)
                newParts |= state.Parts.Add(part);
            if (_current == session)
            {
                ShowLiveNotes();
                if (newParts) Render(full: true, preserveScroll: true);
            }
        }
        catch (Exception error)
        {
            if (_notesRequest != request) return;
            Log($"live notes failed: {error.GetType().Name}");
            state.Status = error is AccountException { NeedsSignIn: true }
                ? "Sign in to ChatGPT in Settings for live notes."
                : "Live notes couldn’t update.";
            state.RetryAfter = DateTimeOffset.UtcNow.AddSeconds(30);
            if (_current == session) ShowLiveNotes();
        }
        finally
        {
            if (_notesRequest == request) _notesRequest = null;
        }
    }

    private void OpenPartSearch(string code)
    {
        try
        {
            var url = PartNumbersInText.SearchUri(code);
            Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            Log($"part search failed: {error.GetType().Name}");
            SetMessage("Couldn’t open RSP Supply search.");
        }
    }
}
