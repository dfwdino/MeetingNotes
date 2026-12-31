using MeetingNotes.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace MeetingNotes.Views;

// The find box on the Summary and Transcript tabs. It searches the text on screen,
// so unlocked encrypted meetings work and nothing decrypted leaves the page.
public partial class MeetingDetailView
{
    private readonly List<(WpfTextBox Box, int Start)> _findMatches = [];
    private readonly List<FindHighlightAdorner> _findHighlights = [];
    private DispatcherTimer? _findTimer;
    private Window? _findWindow;
    private int _findIndex;

    private void SetupFind()
    {
        _findTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _findTimer.Tick += (_, _) => RefreshFind(jump: true);

        // Ctrl+F has to work while the focus is still in the meeting list, so listen on the window
        Loaded += (_, _) =>
        {
            _findWindow?.PreviewKeyDown -= Window_FindKeyDown;
            _findWindow = Window.GetWindow(this);
            _findWindow?.PreviewKeyDown += Window_FindKeyDown;
        };
        Unloaded += (_, _) =>
        {
            _findTimer.Stop();
            _findWindow?.PreviewKeyDown -= Window_FindKeyDown;
            _findWindow = null;
        };
    }

    private void Window_FindKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control || !FindBar.IsVisible) return;
        FindBox.Focus();
        FindBox.SelectAll();
        e.Handled = true;
    }

    private void FindBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _findTimer?.Stop();
        if (FindBox.Text.Length == 0)
            RefreshFind(jump: false);
        else
            _findTimer?.Start();
    }

    private void FindBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when _findTimer?.IsEnabled == true:
                RefreshFind(jump: true);   // typed and pressed Enter before the delay ran out
                break;
            case Key.Enter:
                MoveFind(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
                break;
            case Key.Escape:
                FindBox.Text = string.Empty;
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void FindPrevious_Click(object sender, RoutedEventArgs e) => MoveFind(-1);
    private void FindNext_Click(object sender, RoutedEventArgs e) => MoveFind(1);
    private void FindOtherTab_Click(object sender, RoutedEventArgs e) =>
        SwitchTab(TranscriptPanel.Visibility == Visibility.Visible ? "Summary" : "Transcript");

    private void TranscriptText_TextChanged(object sender, TextChangedEventArgs e) => RefreshFind(jump: false);

    // Only the matches in view are painted, so paint again when the view moves
    private void Find_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        foreach (var highlight in _findHighlights)
            highlight.InvalidateVisual();
    }

    /// <summary>
    /// Searches the visible tab again. <paramref name="jump"/> starts from the first match and scrolls to it;
    /// otherwise the text changed underneath (timestamps toggled, summary streaming in) and the page stays put.
    /// </summary>
    private void RefreshFind(bool jump)
    {
        _findTimer?.Stop();
        foreach (var highlight in _findHighlights)
            (VisualTreeHelper.GetParent(highlight) as AdornerLayer)?.Remove(highlight);
        _findHighlights.Clear();
        _findMatches.Clear();

        var query = FindBox.Text.Trim();
        var onTranscript = TranscriptPanel.Visibility == Visibility.Visible;
        var onSummary = SummaryPanel.Visibility == Visibility.Visible;
        if (query.Length == 0 || !(onTranscript || onSummary))
        {
            ShowFindStatus(null, 0, onTranscript);
            return;
        }

        UpdateLayout();   // the tab may have just appeared; the summary cards do not exist before layout
        IEnumerable<WpfTextBox> boxes = onTranscript ? [TranscriptText] : TextBoxesIn(SummaryCards);
        foreach (var box in boxes)
        {
            var starts = FindAll(box.Text, query);
            if (starts.Count == 0) continue;

            _findMatches.AddRange(starts.Select(start => (box, start)));
            if (AdornerLayer.GetAdornerLayer(box) is not { } layer) continue;
            var highlight = new FindHighlightAdorner(box, onTranscript ? TranscriptScroll : SummaryPanel, starts, query.Length);
            layer.Add(highlight);
            _findHighlights.Add(highlight);
        }

        var elsewhere = onTranscript
            ? (SummaryCards.ItemsSource as IEnumerable<SummarySection> ?? [])
                .Sum(s => FindAll(s.Title, query).Count + FindAll(s.Body, query).Count)
            : FindAll(TranscriptText.Text, query).Count;

        _findIndex = jump ? 0 : Math.Clamp(_findIndex, 0, Math.Max(0, _findMatches.Count - 1));
        ShowFindStatus(query, elsewhere, onTranscript);
        MarkCurrentMatch(scroll: jump);
    }

    private void MoveFind(int step)
    {
        if (_findMatches.Count == 0) return;
        _findIndex = (_findIndex + step + _findMatches.Count) % _findMatches.Count;
        FindStatus.Text = $"{_findIndex + 1} of {_findMatches.Count}";
        MarkCurrentMatch(scroll: true);
    }

    private void MarkCurrentMatch(bool scroll)
    {
        if (_findMatches.Count == 0) return;
        var (box, start) = _findMatches[_findIndex];
        foreach (var highlight in _findHighlights)
            highlight.CurrentStart = highlight.AdornedElement == box ? start : -1;

        if (!scroll) return;
        var rect = box.GetRectFromCharacterIndex(start);
        if (rect.IsEmpty) return;
        rect.Inflate(0, 60);   // keep a few lines of context around the match
        box.BringIntoView(rect);
    }

    private void ShowFindStatus(string? query, int elsewhere, bool onTranscript)
    {
        FindStatus.Text = query is null ? string.Empty
            : _findMatches.Count == 0 ? "No matches"
            : $"{_findIndex + 1} of {_findMatches.Count}";
        FindPreviousButton.IsEnabled = FindNextButton.IsEnabled = _findMatches.Count > 0;
        FindOtherTabButton.Content = $"{elsewhere} in {(onTranscript ? "Summary" : "Transcript")}";
        FindOtherTabButton.Visibility = elsewhere > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static List<int> FindAll(string text, string query)
    {
        List<int> starts = [];
        for (var i = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); i >= 0;
             i = text.IndexOf(query, i + query.Length, StringComparison.OrdinalIgnoreCase))
            starts.Add(i);
        return starts;
    }

    private static IEnumerable<WpfTextBox> TextBoxesIn(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is WpfTextBox box)
                yield return box;
            else
                foreach (var nested in TextBoxesIn(child))
                    yield return nested;
        }
    }
}
