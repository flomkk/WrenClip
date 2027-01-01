// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>A gallery entry that can be assigned to a day.</summary>
internal interface IDayItem
{
    string FilePath { get; }
    DateTime Modified { get; }
    bool IsPicked { get; }
    /// <summary>"3 clips", "1 image" …, the entries all belong to the same day.</summary>
    string CountText(IReadOnlyList<IDayItem> day);
    /// <summary>Beside the day: the game if there is only one, otherwise the number.</summary>
    string DayText(IReadOnlyList<IDayItem> day);
}

/// <summary>
/// Tiles next to each other as in a WrapPanel. If IsGrouped is on, a heading stands above the first tile of each day ("Today Call of Duty").
/// The days flow on without a gap; a row in which a day begins gets the height of the heading in addition.
/// The panel paints the headings itself: that way the list's entries remain exactly the tiles, and everything else
/// (filter, gliding into place, keyboard) doesn't need to know about them.
/// </summary>
internal sealed class DayPanel : Panel
{
    private const double HeadHeight = 30;

    public static readonly DependencyProperty IsGroupedProperty = DependencyProperty.Register(nameof(IsGrouped), typeof(bool), typeof(DayPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public bool IsGrouped { get => (bool)GetValue(IsGroupedProperty); set => SetValue(IsGroupedProperty, value); }

    /// <summary>While something is selected, "Select all" appears next to every heading (ClipPicker).</summary>
    public bool CanPick { get; set; }

    public static readonly RoutedEvent PickDayEvent = EventManager.RegisterRoutedEvent("PickDay", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(DayPanel));

    private readonly List<(Rect Area, List<IDayItem> Items)> _links = [];
    private int _hover = -1;
    private readonly List<Point> _slots = [];
    private readonly List<(double X, double Y, string Day, string Info, int From, int Items)> _heads = [];

    protected override Size MeasureOverride(Size available)
    {
        _slots.Clear();
        var before = _heads.ToArray();
        _heads.Clear();
        double x = 0, y = 0, tall = 0, right = 0;
        int rowStart = 0, rowHeads = 0;
        DateTime? day = null;
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            UIElement child = InternalChildren[i];
            child.Measure(free);
            Size size = child.DesiredSize;
            if (x > 0 && x + size.Width > available.Width + 0.01) EndRow(i);
            if (IsGrouped && Item(child) is { } item && item.Modified.Date != day)
            {
                day = item.Modified.Date;
                var same = new List<IDayItem>();
                for (int k = i; k < InternalChildren.Count && Item(InternalChildren[k]) is { } next && next.Modified.Date == day; k++) same.Add(next);
                _heads.Add((x, y, DayName(day.Value), item.DayText(same), i, same.Count));
                rowHeads++;
            }
            _slots.Add(new Point(x, y));
            x += size.Width;
            right = Math.Max(right, x);
            tall = Math.Max(tall, size.Height);
        }
        EndRow(InternalChildren.Count);

        void EndRow(int end)
        {
            if (rowHeads > 0)  // all tiles of the row move down, so they stay in line
            {
                for (int k = rowStart; k < end; k++) _slots[k] = new Point(_slots[k].X, y + HeadHeight);
                y += HeadHeight;
            }
            y += tall;
            (x, tall, rowStart, rowHeads) = (0, 0, end, 0);
        }

        if (!before.SequenceEqual(_heads)) InvalidateVisual();
        return new Size(double.IsInfinity(available.Width) ? right : Math.Min(right, available.Width), y);
    }

    protected override Size ArrangeOverride(Size final)
    {
        for (int i = 0; i < InternalChildren.Count && i < _slots.Count; i++)
            InternalChildren[i].Arrange(new Rect(_slots[i], InternalChildren[i].DesiredSize));
        return final;
    }

    protected override void OnRender(DrawingContext dc)
    {
        _links.Clear();
        if (_heads.Count == 0) return;
        bool pick = CanPick && ClipPicker.Instance.IsActive;
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var strong = (Brush)FindResource("TextBrush");
        var muted = (Brush)FindResource("MutedBrush");
        var display = new Typeface((FontFamily)FindResource("DisplayFont"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var plain = new Typeface((FontFamily)FindResource("UiFont"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        for (int h = 0; h < _heads.Count; h++)
        {
            var (x, y, day, info, from, items) = _heads[h];
            // Up to the next day in the same row
            double room = (h + 1 < _heads.Count && _heads[h + 1].Y == y ? _heads[h + 1].X : ActualWidth) - x - GalleryMetrics.Gap;
            var name = Text(day, display, 13.5, strong, room);
            dc.DrawText(name, new Point(x, y + 2));
            double at = name.WidthIncludingTrailingWhitespace + 8;
            if (!pick || from + items > InternalChildren.Count)
            {
                if (room - at < 24) continue;
                var more = Text(info, plain, 13, muted, room - at);
                dc.DrawText(more, new Point(x + at, y + 2 + name.Baseline - more.Baseline));
                continue;
            }
            var rows = Enumerable.Range(from, items).Select(i => Item(InternalChildren[i])).OfType<IDayItem>().ToList();
            var link = Text(rows.All(r => r.IsPicked) ? L.T("Abwählen") : L.T("Alle auswählen"), new Typeface(plain.FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                13, _hover == _links.Count ? strong : muted, Math.Max(24, room - at - 16));
            var area = new Rect(x + at - 2, y, link.WidthIncludingTrailingWhitespace + 16, 23);
            dc.DrawRoundedRectangle(_hover == _links.Count ? (Brush)FindResource("PanelBrush") : Brushes.Transparent, null, area, 4, 4);
            dc.DrawText(link, new Point(area.X + 8, y + 2 + name.Baseline - link.Baseline));
            _links.Add((area, rows));
        }

        FormattedText Text(string text, Typeface face, double size, Brush brush, double width) => new(text, Lang.Culture, FlowDirection.LeftToRight, face, size, brush, dip)
        {
            MaxTextWidth = Math.Max(1, width), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis,
        };
    }

    private void Hover(int link)
    {
        if (link == _hover) return;
        _hover = link;
        Cursor = link >= 0 ? Cursors.Hand : null;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Hover(_links.FindIndex(l => l.Area.Contains(e.GetPosition(this))));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        Hover(-1);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        PickAt(e.GetPosition(this));
    }

    private void PickAt(Point at)
    {
        int link = _links.FindIndex(l => l.Area.Contains(at));
        if (link >= 0) RaiseEvent(new PickDayEventArgs(_links[link].Items));
    }

    internal sealed class PickDayEventArgs(IReadOnlyList<IDayItem> items) : RoutedEventArgs(PickDayEvent)
    {
        public IReadOnlyList<IDayItem> Items { get; } = items;
    }

    /// <summary>Only repaint: the selection has changed, the places have not.</summary>
    public static void Repaint(ItemsControl list)
    {
        if (list.ItemContainerGenerator.ContainerFromIndex(0) is { } first && VisualTreeHelper.GetParent(first) is DayPanel panel) panel.InvalidateVisual();
    }

    /// <summary>Rewrite headings, for example at midnight.</summary>
    public static void Refresh(params ItemsControl[] lists)
    {
        foreach (var list in lists)
            if (list.ItemContainerGenerator.ContainerFromIndex(0) is { } first && VisualTreeHelper.GetParent(first) is DayPanel panel) panel.InvalidateMeasure();
    }

    private static IDayItem? Item(UIElement child) => (child as ContentPresenter)?.Content as IDayItem;

    private static string DayName(DateTime day) =>
        day == DateTime.Today ? L.T("Heute") : day == DateTime.Today.AddDays(-1) ? L.T("Gestern") : Lang.Day(day);
}
