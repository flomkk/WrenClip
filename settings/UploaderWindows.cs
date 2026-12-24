// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Small windows around uploading. They also work without the main window (ShotHost).
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

internal static class UploaderUi
{
    public static Window? Owner => Application.Current.MainWindow is MainWindow { IsVisible: true } main ? main : null;

    private static T Res<T>(string key) => (T)Application.Current.FindResource(key);

    /// <summary>Borderless window with the card of the dialogs.</summary>
    internal static Window Card(string title, UIElement content, double width)
    {
        var window = new Window
        {
            Title = title, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.Height, Width = width,
            Background = Res<Brush>("PanelBrush"), Foreground = Res<Brush>("TextBrush"), FontFamily = Res<FontFamily>("UiFont"), FontSize = 13, Topmost = true,
        };
        var stack = new StackPanel { Margin = new Thickness(20) };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        stack.Children.Add(content);
        window.Content = new Border { BorderBrush = Res<Brush>("MenuStrokeBrush"), BorderThickness = new Thickness(1), Child = stack };
        window.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) window.DragMove();
        };
        return window;
    }

    private static void Center(Window window)
    {
        if (Owner is { } owner)
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    private static Button MakeButton(string text, string style = "Btn") =>
        new() { Content = text, Style = Res<Style>(style), MinWidth = 100, Height = 34, Margin = new Thickness(8, 0, 0, 0) };

    public sealed class Prompts : IUploadPrompts
    {
        public string? Select(string[] values)
        {
            var list = new StackPanel();
            var window = Card(L.T("Bitte auswählen"), list, 360);
            string? chosen = null;
            foreach (string value in values)
            {
                var button = new Button { Content = new TextBlock { Text = value, TextTrimming = TextTrimming.CharacterEllipsis }, Style = Res<Style>("Btn"), Height = 34, Margin = new Thickness(0, 0, 0, 6) };
                button.Click += (_, _) => { chosen = value; window.Close(); };
                list.Children.Add(button);
            }
            var cancel = MakeButton(L.T("Abbrechen"));
            cancel.HorizontalAlignment = HorizontalAlignment.Right;
            cancel.IsCancel = true;
            cancel.Click += (_, _) => window.Close();
            list.Children.Add(cancel);
            Center(window);
            window.ShowDialog();
            return chosen;
        }

        public string? Input(string title, string defaultText) =>
            AppDialog.Prompt(Owner, title, L.T("Der Uploader braucht eine Eingabe."), defaultText, "OK");

        public void Output(string title, string text)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBox { Text = text, Style = Res<Style>("Input"), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Height = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top, Padding = new Thickness(8) });
            var window = Card(title, content, 520);
            var close = MakeButton(L.T("Schließen"), "BtnPrimary");
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.Margin = new Thickness(0, 14, 0, 0);
            close.IsCancel = close.IsDefault = true;
            close.Click += (_, _) => window.Close();
            content.Children.Add(close);
            Center(window);
            window.ShowDialog();
        }
    }
}

/// <summary>Progress at the bottom right, without taking focus. Only appears if the upload takes longer.</summary>
internal sealed class UploadProgressWindow : IDisposable, IProgress<double>
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly ProgressBar _bar = new() { Height = 6, Maximum = 1 };
    private readonly TextBlock _state = new() { Margin = new Thickness(0, 8, 0, 0), FontSize = 12 };
    private readonly Window _window;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _delay = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private bool _closed;

    public CancellationToken Token => _cancel.Token;

    public UploadProgressWindow(string title, string message)
    {
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = message, Margin = new Thickness(0, 0, 0, 10), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)Application.Current.FindResource("MutedBrush") });
        _bar.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
        content.Children.Add(_bar);
        content.Children.Add(_state);
        var cancel = new Button { Content = L.T("Abbrechen"), Style = (Style)Application.Current.FindResource("Btn"), Height = 30, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        cancel.Click += (_, _) => _cancel.Cancel();
        content.Children.Add(cancel);
        _window = UploaderUi.Card(title, content, 340);
        _window.ShowActivated = false;
        _window.ShowInTaskbar = false;
        _window.WindowStartupLocation = WindowStartupLocation.Manual;
        _window.Left = -6000;
        _window.ContentRendered += (_, _) => Place();
        _window.SizeChanged += (_, _) => Place();
        _delay.Tick += (_, _) =>
        {
            _delay.Stop();
            if (!_closed) _window.Show();
        };
        _delay.Start();
    }

    private void Place()
    {
        Rect area = SystemParameters.WorkArea;
        _window.Left = area.Right - _window.ActualWidth - 16;
        _window.Top = area.Bottom - _window.ActualHeight - 16;
    }

    public void Report(double value) => _dispatcher.BeginInvoke(() =>
    {
        _bar.Value = value;
        _state.Text = value >= 1 ? L.T("Warte auf die Antwort …") : L.F("{0} % gesendet", (int)(value * 100));
    });

    public void Dispose()
    {
        _closed = true;
        _delay.Stop();
        _window.Close();
    }
}
