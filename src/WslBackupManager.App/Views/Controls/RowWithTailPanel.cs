using System.Windows;
using System.Windows.Controls;

namespace WslBackupManager.App.Views.Controls;

/// <summary>
/// A row of children at their own width, and a last child (the tail) that takes the room left over. When that room is less than the
/// tail's <see cref="FrameworkElement.MinWidth"/>, the tail gets a row of its own underneath, the full width: a heading in it is never
/// squeezed until it breaks in the middle of a word. A child before the tail that doesn't fit starts a new row too, so nothing is cut off.
/// </summary>
public sealed class RowWithTailPanel : Panel
{
    /// <summary>The gap between two rows.</summary>
    public double RowSpacing { get; set; } = 8;

    /// <summary>How many rows the last layout pass made.</summary>
    public int Rows { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = InternalChildren.Count;
        for (var i = 0; i < count - 1; i++)
            InternalChildren[i].Measure(new Size(double.PositiveInfinity, availableSize.Height));
        return Layout(availableSize.Width, (tail, width) => tail.Measure(new Size(width, availableSize.Height)), null);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, null, (child, place) => child.Arrange(place));
        return finalSize;
    }

    /// <summary>One walk for both passes: where each child goes, and what the whole takes.</summary>
    private Size Layout(double width, Action<UIElement, double>? measureTail, Action<UIElement, Rect>? arrange)
    {
        var count = InternalChildren.Count;
        double x = 0, y = 0, rowHeight = 0, widest = 0;
        Rows = count == 0 ? 0 : 1;

        void NewRow()
        {
            widest = Math.Max(widest, x);
            y += rowHeight + RowSpacing;
            x = 0;
            rowHeight = 0;
            Rows++;
        }

        for (var i = 0; i < count; i++)
        {
            var child = InternalChildren[i];
            var isTail = i == count - 1;
            if (!isTail)
            {
                if (x > 0 && x + child.DesiredSize.Width > width)
                    NewRow();
                arrange?.Invoke(child, new Rect(x, y, child.DesiredSize.Width, child.DesiredSize.Height));
                x += child.DesiredSize.Width;
                rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
                continue;
            }
            // With nothing before it in the row, the tail is the row.
            if (x > 0 && !double.IsInfinity(width) && width - x < ((child as FrameworkElement)?.MinWidth ?? 0))
                NewRow();
            var room = Math.Max(0, width - x);
            measureTail?.Invoke(child, room);
            arrange?.Invoke(child, new Rect(x, y, double.IsInfinity(room) ? child.DesiredSize.Width : room, child.DesiredSize.Height));
            x += child.DesiredSize.Width;
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
        }
        return new Size(Math.Max(widest, x), y + rowHeight);
    }
}
