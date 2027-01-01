// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>Icon of a card or dialog in the accent color, red for errors and deleting. Without a surface of its own.</summary>
public sealed class BannerTile : FrameworkElement
{
    public BannerTile() => Accent.Watch(this);

    public static readonly DependencyProperty GlyphProperty = Register(nameof(Glyph), "");
    public static readonly DependencyProperty GlyphSizeProperty = Register(nameof(GlyphSize), 24.0);
    public static readonly DependencyProperty IsDangerProperty = Register(nameof(IsDanger), false);

    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public double GlyphSize { get => (double)GetValue(GlyphSizeProperty); set => SetValue(GlyphSizeProperty, value); }
    public bool IsDanger { get => (bool)GetValue(IsDangerProperty); set => SetValue(IsDangerProperty, value); }

    private static DependencyProperty Register<T>(string name, T value) =>
        DependencyProperty.Register(name, typeof(T), typeof(BannerTile), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Color of the icon; null = accent, red for danger.</summary>
    public Brush? Ink { get; set; }

    protected override void OnRender(DrawingContext dc)
    {
        if (Glyph.Length == 0 || ActualWidth < 1 || ActualHeight < 1) return;
        var text = new FormattedText(Glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface((FontFamily)FindResource("IconFont"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            GlyphSize, Ink ?? (Brush)FindResource(IsDanger ? "DangerHoverBrush" : "AccentBrush"), VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(text, new Point((ActualWidth - text.Width) / 2, (ActualHeight - text.Height) / 2));
    }
}

/// <summary>Title of a settings page, first element of every page. The style SettingsTabs shows it above the page.</summary>
public sealed class BannerHead : Control
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(BannerHead), new PropertyMetadata(""));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
}


