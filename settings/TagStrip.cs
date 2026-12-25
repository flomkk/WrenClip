// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Lines chips up side by side and wraps to at most MaxRows rows. The last element is the indicator for
/// the rest ("+2"): it only appears if not all chips fit, and gets the count via ShowHidden.
/// </summary>
internal class ChipPanel : Panel
{
    public int MaxRows { get; set; } = 1;
    public double Gap { get; set; } = 5;

    /// <summary>Show the indicator for the rest even if everything fits (for collapsing).</summary>
    public bool KeepRest { get; set; }

    /// <summary>Labels the indicator for the rest with the number of missing chips.</summary>
    public Action<int>? ShowHidden { get; set; }

    private readonly List<Rect> _slots = new();  // per visible element; empty rectangle = does not fit

    protected override Size MeasureOverride(Size available)
    {
        _slots.Clear();
        int count = InternalChildren.Count - 1;
        if (count < 1) return new Size();
        UIElement rest = InternalChildren[count];
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        for (int i = 0; i < count; i++) InternalChildren[i].Measure(free);

        for (int shown = count; shown >= 1; shown--)
        {
            bool withRest = shown < count || KeepRest;
            if (withRest)
            {
                ShowHidden?.Invoke(count - shown);
                rest.Measure(free);
            }
            if (shown == 1 && (MaxRows == 1 || InternalChildren[0].DesiredSize.Width > available.Width))  // the first chip is always there, shortened if need be
            {
                double room = available.Width - (withRest ? rest.DesiredSize.Width + Gap : 0);
                if (InternalChildren[0].DesiredSize.Width > room) InternalChildren[0].Measure(new Size(Math.Max(0, room), double.PositiveInfinity));
            }
            if (Place(shown, withRest, available.Width) is { } size) return size;
        }
        return Place(1, withRest: true, double.PositiveInfinity) ?? new Size();  // narrower than the indicator itself
    }

    private Size? Place(int shown, bool withRest, double width)
    {
        _slots.Clear();
        double x = 0, y = 0, right = 0, rowHeight = 0;
        int rows = 1;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            bool isRest = i == InternalChildren.Count - 1;
            if (isRest ? !withRest : i >= shown)
            {
                _slots.Add(Rect.Empty);
                continue;
            }
            Size size = InternalChildren[i].DesiredSize;
            if (x > 0 && x + size.Width > width + 0.01)
            {
                if (++rows > MaxRows) return null;
                x = 0;
                y += rowHeight + Gap;
                rowHeight = 0;
            }
            _slots.Add(new Rect(new Point(x, y), size));
            x += size.Width + Gap;
            right = Math.Max(right, x - Gap);
            rowHeight = Math.Max(rowHeight, size.Height);
        }
        return new Size(Math.Min(right, width), y + rowHeight);
    }

    protected override Size ArrangeOverride(Size final)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            bool visible = i < _slots.Count && !_slots[i].IsEmpty;
            InternalChildren[i].Arrange(visible ? _slots[i] : new Rect());
            InternalChildren[i].SetValue(ClipProperty, visible ? null : Geometry.Empty);  // border lines would otherwise be visible as a dot
            if (InternalChildren[i] is Control control) control.Focusable = visible;  // otherwise the Tab key would get stuck invisibly
        }
        return final;
    }
}

/// <summary>The tags in the second row of a card: color dot and name of the first, further ones only as dots. No space without tags.</summary>
internal sealed class TagLine : StackPanel
{
    private const int Dots = 3;

    public static readonly DependencyProperty TagsProperty = DependencyProperty.Register(nameof(Tags), typeof(IReadOnlyList<ClipTag>), typeof(TagLine),
        new PropertyMetadata(null, (d, _) => ((TagLine)d).Rebuild()));

    public IReadOnlyList<ClipTag>? Tags
    {
        get => (IReadOnlyList<ClipTag>?)GetValue(TagsProperty);
        set => SetValue(TagsProperty, value);
    }

    public static readonly DependencyProperty OnlyDotsProperty = DependencyProperty.Register(nameof(OnlyDots), typeof(bool), typeof(TagLine),
        new PropertyMetadata(false, (d, _) => ((TagLine)d).Rebuild()));

    /// <summary>Without the name of the first tag: next to the name of a game there is no room for it.</summary>
    public bool OnlyDots
    {
        get => (bool)GetValue(OnlyDotsProperty);
        set => SetValue(OnlyDotsProperty, value);
    }

    public TagLine()
    {
        Orientation = Orientation.Horizontal;
        Margin = new Thickness(0, 0, 11, 0);
        Visibility = Visibility.Collapsed;
    }

    private void Rebuild()
    {
        Children.Clear();
        Visibility = Tags is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (Tags is not { Count: > 0 } tags) return;
        for (int i = Math.Min(tags.Count, Dots) - 1; i >= 0; i--)
            Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = tags[i].Fill, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, i > 0 ? 3 : 7, 0) });
        AutomationProperties.SetName(this, string.Join(", ", tags.Select(t => t.Name)));
        Margin = new Thickness(0, 0, OnlyDots ? 0 : 11, 0);
        if (OnlyDots) return;
        var name = new TextBlock { Text = tags[0].Name, FontSize = 13, MaxWidth = 92, TextTrimming = TextTrimming.CharacterEllipsis };
        name.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Children.Add(name);
    }
}

/// <summary>The tags of a video as one row of small chips (newest clip). Without tags it takes no space.</summary>
internal sealed class TagStrip : ChipPanel
{
    public static readonly DependencyProperty TagsProperty = DependencyProperty.Register(nameof(Tags), typeof(IReadOnlyList<ClipTag>), typeof(TagStrip),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure, (d, _) => ((TagStrip)d).Rebuild()));

    public IReadOnlyList<ClipTag>? Tags
    {
        get => (IReadOnlyList<ClipTag>?)GetValue(TagsProperty);
        set => SetValue(TagsProperty, value);
    }

    private void Rebuild()
    {
        InternalChildren.Clear();
        ShowHidden = null;
        Visibility = Tags is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (Tags is not { Count: > 0 } tags) return;
        foreach (var tag in tags) InternalChildren.Add(Chip(tag, onImage: true));
        var text = new TextBlock { Foreground = Brushes.White };
        InternalChildren.Add(Frame(text, (Brush)FindResource("BadgeBrush")));
        ShowHidden = hidden => text.Text = "+" + hidden;
    }

    /// <summary>A chip: color dot and name. On images with a dark backing like the other badges, otherwise neutral gray.</summary>
    public static Border Chip(ClipTag tag, bool onImage)
    {
        var line = new DockPanel();
        line.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = tag.Fill, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        line.Children.Add(new TextBlock { Text = tag.Name, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis });
        var chip = Frame(line, (Brush)Application.Current.FindResource(onImage ? "BadgeBrush" : "ControlBrush"));
        AutomationProperties.SetName(chip, tag.Name);
        return chip;
    }

    private static Border Frame(UIElement child, Brush background)
    {
        var frame = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 7, 2),
            Background = background,
            SnapsToDevicePixels = true,
            Child = child,
        };
        System.Windows.Documents.TextElement.SetFontSize(frame, 12);
        System.Windows.Documents.TextElement.SetFontWeight(frame, FontWeights.SemiBold);
        return frame;
    }
}
