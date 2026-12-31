using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace MeetingNotes.Views;

/// <summary>
/// Paints the find-box matches over a read-only text box, the current one stronger than the rest.
/// Only the part scrolled into view is painted (call InvalidateVisual on scroll): measuring every match
/// of a common letter in a long transcript froze the page for minutes.
/// </summary>
public sealed class FindHighlightAdorner : Adorner
{
    private readonly WpfTextBox _box;
    private readonly ScrollViewer _viewer;
    private readonly List<int> _starts;
    private readonly int _length;

    public FindHighlightAdorner(WpfTextBox box, ScrollViewer viewer, List<int> starts, int length) : base(box)
    {
        _box = box;
        _viewer = viewer;
        _starts = starts;
        _length = length;
        IsHitTestVisible = false;   // the text underneath stays selectable
    }

    /// <summary>Start of the current match, or -1 when it is in another text box.</summary>
    public int CurrentStart
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateVisual();
        }
    } = -1;

    protected override void OnRender(DrawingContext dc)
    {
        if (TryFindResource("StripeBrush") is not SolidColorBrush { Color: var color }) return;

        var normal  = new SolidColorBrush(color) { Opacity = 0.3 };
        var outline = new System.Windows.Media.Pen(new SolidColorBrush(color), 1.5);
        var (first, last) = VisibleCharacters();
        var i = _starts.BinarySearch(first - _length);   // a match can begin just above the visible part
        for (i = i < 0 ? ~i : i; i < _starts.Count && _starts[i] <= last; i++)
            foreach (var rect in MatchRects(_starts[i]))
                dc.DrawRoundedRectangle(normal, _starts[i] == CurrentStart ? outline : null, rect, 2, 2);
    }

    private (int First, int Last) VisibleCharacters()
    {
        var visible = _viewer.TransformToDescendant(_box)
            .TransformBounds(new Rect(0, 0, _viewer.ActualWidth, _viewer.ActualHeight));
        visible.Intersect(new Rect(_box.RenderSize));
        if (visible.IsEmpty) return (0, -1);

        return (_box.GetCharacterIndexFromPoint(visible.TopLeft, snapToText: true),
                _box.GetCharacterIndexFromPoint(visible.BottomRight, snapToText: true));
    }

    // One rectangle per displayed line, because a match can wrap. Works from character positions only:
    // the TextBox line APIs throw while WPF is still laying out a long transcript in the background.
    private IEnumerable<Rect> MatchRects(int start)
    {
        var last = start + _length - 1;
        if (last >= _box.Text.Length) yield break;

        var left = _box.GetRectFromCharacterIndex(start);
        var right = _box.GetRectFromCharacterIndex(last, trailingEdge: true);
        if (left.IsEmpty || right.IsEmpty) yield break;   // not laid out yet; painted again when the box grows

        if (left.Top == right.Top)
        {
            yield return new Rect(left.TopLeft, right.BottomRight);
            yield break;
        }

        var line = CharRect(start);
        for (var i = start + 1; i <= last; i++)
        {
            var next = CharRect(i);
            if (next.Top == line.Top)
            {
                line.Union(next);
                continue;
            }
            yield return line;
            line = next;
        }
        yield return line;
    }

    private Rect CharRect(int index)
    {
        var left = _box.GetRectFromCharacterIndex(index);
        var right = _box.GetRectFromCharacterIndex(index, trailingEdge: true);
        return left.IsEmpty || right.IsEmpty ? Rect.Empty : new Rect(left.TopLeft, right.BottomRight);
    }
}
