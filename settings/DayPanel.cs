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
}

/// <summary>
/// Tiles next to each other as in a WrapPanel. If IsGrouped is on, each day starts a new row with a heading ("Today 3 clips").
/// The panel paints the headings itself: that way the list's entries remain exactly the tiles, and everything else
/// (filter, gliding into place, keyboard) doesn't need to know about them.
/// </summary>
internal sealed class DayPanel : Panel
{
    private const double TextHeight = 24, Below = 12, Above = 14, First = 8;

    public static readonly DependencyProperty IsGroupedProperty = DependencyProperty.Register(nameof(IsGrouped), typeof(bool), typeof(DayPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public bool IsGrouped { get => (bool)GetValue(IsGroupedProperty); set => SetValue(IsGroupedProperty, value); }

    /// <summary>While something is selected, "Select all" appears next to every heading (ClipPicker).</summary>
    public bool CanPick { get; set; }

    public static readonly RoutedEvent PickDayEvent = EventManager.RegisterRoutedEvent("PickDay", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(DayPanel));

    private readonly List<(Rect Area, List<IDayItem> Items)> _links = [];
    private int _hover = -1;
    private readonly List<Point> _slots = [];
    private readonly List<(double Y, string Day, string Count, int From, int Items)> _heads = [];

    protected override Size MeasureOverride(Size available)
    {
        _slots.Clear();
        var before = _heads.ToArray();
        _heads.Clear();
        double x = 0, y = 0, row = 0, right = 0;
        DateTime? day = null;
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            UIElement child = InternalChildren[i];
            child.Measure(free);
            Size size = child.DesiredSize;
            if (IsGrouped && Item(child) is { } item && item.Modified.Date != day)
            {
                day = item.Modified.Date;
                var same = new List<IDayItem>();
                for (int k = i; k < InternalChildren.Count && Item(InternalChildren[k]) is { } next && next.Modified.Date == day; k++) same.Add(next);
                y += row + (_heads.Count > 0 ? Above : First);
                _heads.Add((y, Name(day.Value), item.CountText(same), i, same.Count));
                y += TextHeight + Below;
                (x, row) = (0, 0);
            }
            else if (x > 0 && x + size.Width > available.Width + 0.01)
            {
                y += row;
                (x, row) = (0, 0);
            }
            _slots.Add(new Point(x, y));
            x += size.Width;
            right = Math.Max(right, x);
            row = Math.Max(row, size.Height);
        }
        if (!before.SequenceEqual(_heads)) InvalidateVisual();
        return new Size(double.IsInfinity(available.Width) ? right : Math.Min(right, available.Width), y + row);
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
        foreach (var (y, day, count, from, items) in _heads)
        {
            var name = new FormattedText(day, Lang.Culture, FlowDirection.LeftToRight, display, 17, strong, dip);
            var info = new FormattedText(count, Lang.Culture, FlowDirection.LeftToRight, plain, 13, muted, dip);
            dc.DrawText(name, new Point(0, y));
            dc.DrawText(info, new Point(name.WidthIncludingTrailingWhitespace + 10, y + name.Baseline - info.Baseline));
            if (!pick || from + items > InternalChildren.Count) continue;
            var rows = Enumerable.Range(from, items).Select(i => Item(InternalChildren[i])).OfType<IDayItem>().ToList();
            var link = new FormattedText(rows.All(r => r.IsPicked) ? L.T("Abwählen") : L.T("Alle auswählen"), Lang.Culture, FlowDirection.LeftToRight,
                new Typeface(plain.FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), 13, _hover == _links.Count ? strong : muted, dip);
            double x = name.WidthIncludingTrailingWhitespace + info.WidthIncludingTrailingWhitespace + 20;
            var area = new Rect(x, y - 1, link.WidthIncludingTrailingWhitespace + 20, 26);
            dc.DrawRoundedRectangle(_hover == _links.Count ? (Brush)FindResource("PanelBrush") : Brushes.Transparent, null, area, 6, 6);
            dc.DrawText(link, new Point(x + 10, y + name.Baseline - link.Baseline));
            _links.Add((area, rows));
        }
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

    private static string Name(DateTime day) =>
        day == DateTime.Today ? L.T("Heute") : day == DateTime.Today.AddDays(-1) ? L.T("Gestern") : Lang.Day(day);
}
