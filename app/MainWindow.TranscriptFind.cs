using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RSPAudioRecorder;

public partial class MainWindow
{
    private readonly List<(TextPointer Start, TextPointer End)> _transcriptHits = [];
    private static readonly Brush ActiveFindBrush = Frozen("#F9B955");
    private int _transcriptHit;
    private bool _highlightedPartials;

    private bool HandleTranscriptFindKey(KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && _current != null)
        {
            TranscriptFindBar.Visibility = Visibility.Visible;
            TranscriptFindBox.Focus();
            TranscriptFindBox.SelectAll();
            RefreshTranscriptFind();
        }
        else if (TranscriptFindBar.Visibility == Visibility.Visible && e.Key == Key.Escape)
            CloseTranscriptFind();
        else if (TranscriptFindBar.Visibility == Visibility.Visible &&
                 (e.Key == Key.F3 || e.Key == Key.Enter && TranscriptFindBox.IsKeyboardFocusWithin))
            MoveTranscriptHit(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
        else return false;

        e.Handled = true;
        return true;
    }

    private void CloseTranscriptFind()
    {
        if (TranscriptFindBar.Visibility != Visibility.Visible) return;
        bool hadHighlights = _transcriptHits.Count > 0;
        TranscriptFindBar.Visibility = Visibility.Collapsed;
        _transcriptHits.Clear();
        _transcriptHit = 0;
        _highlightedPartials = false;
        if (_current != null)
        {
            if (hadHighlights) Render(full: true, preserveScroll: true);
            Doc.Focus();
        }
    }

    private void CloseTranscriptFind_Click(object sender, RoutedEventArgs e) => CloseTranscriptFind();
    private void NextTranscriptHit_Click(object sender, RoutedEventArgs e) => MoveTranscriptHit(1);
    private void PreviousTranscriptHit_Click(object sender, RoutedEventArgs e) => MoveTranscriptHit(-1);

    private void TranscriptFindBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        _transcriptHit = 0;
        if (_transcriptHits.Count > 0 && _current != null)
            Render(full: true, preserveScroll: true);
        else RefreshTranscriptFind();
        ShowTranscriptHit(scroll: true);
    }

    private void MoveTranscriptHit(int step)
    {
        if (_transcriptHits.Count == 0) return;
        PaintTranscriptHit(_transcriptHit, HighlightBrush);
        _transcriptHit = (_transcriptHit + step + _transcriptHits.Count) % _transcriptHits.Count;
        PaintTranscriptHit(_transcriptHit, ActiveFindBrush);
        ShowTranscriptHit(scroll: true);
    }

    private void RefreshTranscriptFind()
    {
        if (TranscriptFindBar.Visibility != Visibility.Visible) return;
        _transcriptHits.Clear();
        string query = TranscriptFindBox.Text.Trim();
        if (query.Length > 0)
        {
            foreach (var paragraph in Doc.Document.Blocks.OfType<Paragraph>().Where(p => p.Background != null))
                _transcriptHits.AddRange(FindTranscriptHits(paragraph, query));
        }
        // Applying a background can split preview spans. Rebuild those rows on the
        // next update so the normal partial removal cannot leave highlighted text behind.
        _highlightedPartials |= _transcriptHits.Any(hit => _partials.Any(part =>
            hit.Start.CompareTo(part.inline.ContentEnd) < 0 && hit.End.CompareTo(part.inline.ContentStart) > 0));
        _transcriptHit = Math.Min(_transcriptHit, Math.Max(0, _transcriptHits.Count - 1));
        for (int i = 0; i < _transcriptHits.Count; i++)
            PaintTranscriptHit(i, i == _transcriptHit ? ActiveFindBrush : HighlightBrush);
        ShowTranscriptHit(scroll: false);
    }

    private void PaintTranscriptHit(int index, Brush brush)
    {
        var hit = _transcriptHits[index];
        new TextRange(hit.Start, hit.End).ApplyPropertyValue(TextElement.BackgroundProperty, brush);
    }

    private void ShowTranscriptHit(bool scroll)
    {
        bool found = _transcriptHits.Count != 0;
        NextTranscriptHit.IsEnabled = PreviousTranscriptHit.IsEnabled = found;
        TranscriptFindStatus.Text = found ? $"{_transcriptHit + 1} of {_transcriptHits.Count}"
            : TranscriptFindBox.Text.Trim().Length == 0 ? "" : "No matches";
        if (!found || !scroll) return;
        int target = _transcriptHit;
        Dispatcher.BeginInvoke(() =>
        {
            if (TranscriptFindBar.Visibility != Visibility.Visible || target != _transcriptHit || target >= _transcriptHits.Count) return;
            var match = _transcriptHits[target];
            Rect bounds = match.Start.GetCharacterRect(LogicalDirection.Forward);
            if (!bounds.IsEmpty && (bounds.Top < 0 || bounds.Bottom > Doc.ViewportHeight))
                Doc.ScrollToVerticalOffset(Doc.VerticalOffset + bounds.Top - Doc.ViewportHeight / 3);
        }, DispatcherPriority.Loaded);
    }

    private static IEnumerable<(TextPointer Start, TextPointer End)> FindTranscriptHits(Paragraph paragraph, string query)
    {
        var text = new StringBuilder();
        var runs = new List<(int Offset, TextPointer Pointer)>();
        for (TextPointer? pointer = paragraph.ContentStart;
             pointer != null && pointer.CompareTo(paragraph.ContentEnd) < 0;
             pointer = pointer.GetNextContextPosition(LogicalDirection.Forward))
        {
            var context = pointer.GetPointerContext(LogicalDirection.Forward);
            if (context == TextPointerContext.Text)
            {
                runs.Add((text.Length, pointer));
                text.Append(pointer.GetTextInRun(LogicalDirection.Forward));
            }
            else if (context == TextPointerContext.ElementStart &&
                     pointer.GetAdjacentElement(LogicalDirection.Forward) is LineBreak)
                text.Append('\n');
        }

        string content = text.ToString();
        int startAt = 0;
        while ((startAt = content.IndexOf(query, startAt, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int endAt = startAt + query.Length;
            var start = runs.Last(run => run.Offset <= startAt);
            var end = runs.Last(run => run.Offset < endAt);
            yield return (start.Pointer.GetPositionAtOffset(startAt - start.Offset)!,
                          end.Pointer.GetPositionAtOffset(endAt - end.Offset)!);
            startAt = endAt;
        }
    }
}
