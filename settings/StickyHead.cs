// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Area under a head that stays put when scrolling: invisible at rest, with scrolling it gets lighter than the content and
/// casts a shadow onto it. This makes clear that the content passes underneath. Amount (0 to 1) follows the scroll distance.
/// </summary>
public class HeadBack : Grid
{
    public HeadBack()
    {
        IsHitTestVisible = false;
        Opacity = 0;
        // a narrow gradient instead of a blurred shadow: that would have to be recomputed for every frame while scrolling
        var shade = new LinearGradientBrush(Color.FromArgb(0x6B, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), 90);
        shade.GradientStops.Insert(1, new GradientStop(Color.FromArgb(0x26, 0, 0, 0), 0.4));
        shade.Freeze();
        var shadow = new Border { Height = 18, Margin = new Thickness(0, 0, 0, -18), VerticalAlignment = VerticalAlignment.Bottom, Background = shade };
        var face = new Border { BorderBrush = new SolidColorBrush(Color.FromArgb(0x59, 0, 0, 0)), BorderThickness = new Thickness(0, 0, 0, 1) };
        face.SetResourceReference(Border.BackgroundProperty, "HeadBrush");
        Children.Add(shadow);
        Children.Add(face);
    }

    public double Amount { get => Opacity; set => Opacity = Math.Clamp(value, 0, 1); }
}

/// <summary>Head of a settings page above the scrolling page: once something passes underneath, it gets a surface of its own.</summary>
public sealed class PageHead : Grid
{
    public static readonly DependencyProperty TargetProperty =
        DependencyProperty.Register(nameof(Target), typeof(ScrollViewer), typeof(PageHead), new PropertyMetadata(null, OnTargetChanged));

    public ScrollViewer? Target { get => (ScrollViewer?)GetValue(TargetProperty); set => SetValue(TargetProperty, value); }

    private readonly HeadBack _back = new();

    public PageHead()
    {
        Height = 56;
        VerticalAlignment = VerticalAlignment.Top;
        Children.Add(_back);
    }

    private static void OnTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var head = (PageHead)d;
        if (e.OldValue is ScrollViewer old) old.ScrollChanged -= head.OnScrolled;
        if (e.NewValue is ScrollViewer now) now.ScrollChanged += head.OnScrolled;
    }

    private void OnScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Target) && Target is { } page) _back.Amount = (page.VerticalOffset - 6) / 26;
    }
}
