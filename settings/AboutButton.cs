// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.IO.Path;

namespace WrenClip.Settings;

/// <summary>
/// "About WrenClip" at the bottom of the sidebar: info icon with text, opens a small window with all projects used,
/// their makers and links. The button is drawn by the "About" style (App.xaml).
/// </summary>
public sealed class AboutButton : ToggleButton
{
    /// <summary>Who makes WrenClip.</summary>
    internal const string Author = "flomkk";

    /// <summary>Project, maker, website. The texts belong to the license files in the "licenses" folder.</summary>
    internal static readonly (string Name, string Maker, string Url)[] Credits =
    [
        ("LiteCap", "fabianpriv4t", "https://github.com/fabianpriv4t/litecap"),  // what WrenClip is built on
        ("ShareX", "ShareX Team", "https://github.com/ShareX/ShareX"),  // custom uploaders
        ("FFmpeg", "FFmpeg-Team", "https://ffmpeg.org/"),
        ("x264", "VideoLAN", "https://www.videolan.org/developers/x264.html"),
        ("SVT-AV1", "Alliance for Open Media", "https://gitlab.com/AOMediaCodec/SVT-AV1"),
        ("nv-codec-headers", L.T("FFmpeg und NVIDIA"), "https://github.com/FFmpeg/nv-codec-headers"),
        ("AMF", "AMD", "https://github.com/GPUOpen-LibrariesAndSDKs/AMF"),
        ("Intel VPL", "Intel", "https://intel.github.io/libvpl/"),
        (L.T("PawnIO und Module"), "namazso", "https://pawnio.eu/"),
        (L.T(".NET und WPF"), "Microsoft, .NET Foundation", "https://dotnet.microsoft.com/"),
        ("JSON for Modern C++", "Niels Lohmann", "https://json.nlohmann.me/"),
        ("Inno Setup", "Jordan Russell, Martijn Laan", "https://jrsoftware.org/isinfo.php"),
    ];

    /// <summary>Opens a website or folder. Replaceable for tests.</summary>
    internal static Action<string> Open { get; set; } = target => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();

    internal Popup Popup { get; }

    public AboutButton()
    {
        Popup = new Popup
        {
            PlacementTarget = this, StaysOpen = false, AllowsTransparency = true,
        };
        DropDown.SetPlace(Popup, "Above");
        Checked += (_, _) =>
        {
            Popup.Child ??= Build();
            Popup.IsOpen = true;
        };
        Unchecked += (_, _) => Popup.IsOpen = false;
        Popup.Closed += (_, _) =>
        {
            // Clicking the button itself already closes the window. It must not reopen it right away
            IsHitTestVisible = false;
            Dispatcher.BeginInvoke(() => IsHitTestVisible = true, System.Windows.Threading.DispatcherPriority.Input);
            IsChecked = false;
        };
        Unloaded += (_, _) => Popup.IsOpen = false;
    }

    private Brush Brush(string key) => (Brush)FindResource(key);

    private UIElement Build()
    {
        var list = new StackPanel();
        list.Children.Add(new TextBlock { Text = L.T("Über WrenClip"), FontFamily = (FontFamily)FindResource("DisplayFont"), FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 0, 10, 0) });
        list.Children.Add(new TextBlock { Text = L.F("Entwickelt von {0}", Author), FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 2, 10, 0) });
        list.Children.Add(new TextBlock { Text = L.T("Danke an alle, auf deren Arbeit WrenClip aufbaut."), Foreground = Brush("MutedBrush"), Margin = new Thickness(10, 10, 10, 6) });
        foreach (var (name, maker, url) in Credits)
        {
            var row = new DockPanel();
            var by = new TextBlock { Text = maker, Foreground = Brush("MutedBrush"), Margin = new Thickness(16, 0, 0, 0) };
            DockPanel.SetDock(by, Dock.Right);
            row.Children.Add(by);
            row.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold });
            var link = new Button { Style = (Style)FindResource("AboutRow"), Content = row, ToolTip = url };
            AutomationProperties.SetName(link, $"{name}, {maker}");
            link.Click += (_, _) => Launch(url);
            list.Children.Add(link);
        }

        var footer = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var licenses = new Button { Style = (Style)FindResource("AboutRow"), Content = new TextBlock { Text = L.T("Lizenztexte"), FontWeight = FontWeights.SemiBold, Foreground = Brush("AccentBrush") } };
        licenses.Click += (_, _) => Launch(Path.Combine(Core.AppDir, "licenses"));
        DockPanel.SetDock(licenses, Dock.Right);
        footer.Children.Add(licenses);
        footer.Children.Add(new TextBlock { Text = "GPL 3", Foreground = Brush("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) });
        list.Children.Add(new Rectangle { Height = 1, Fill = Brush("MenuStrokeBrush"), Margin = new Thickness(2, 8, 2, 0) });
        list.Children.Add(footer);

        var card = new Border
        {
            Width = 430, Padding = new Thickness(8, 16, 8, 6), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            Background = Brush("MenuBrush"), BorderBrush = Brush("MenuStrokeBrush"),
            Child = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false },
        };
        TextElementDefaults(card);
        card.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Popup.IsOpen = false;
            Focus();
            e.Handled = true;
        };
        var floating = SoftShadow.Under(card, Elevation.Menu);
        Motion.SetPopIn(floating, true);
        return floating;
    }

    // A popup doesn't reliably inherit the window's font and color
    private void TextElementDefaults(Border card)
    {
        System.Windows.Documents.TextElement.SetFontFamily(card, (FontFamily)FindResource("UiFont"));
        System.Windows.Documents.TextElement.SetFontSize(card, 13);
        System.Windows.Documents.TextElement.SetForeground(card, Brush("TextBrush"));
    }

    private void Launch(string target)
    {
        Popup.IsOpen = false;
        if (!target.StartsWith("https://", StringComparison.Ordinal) && !Directory.Exists(target)) return;
        try { Open(target); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { DebugLog.Write("WARN", $"Cannot open {target}: {e.Message}"); }
    }
}
