// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace WrenClip.Settings;

/// <summary>A game of the own list (games/games.txt). The logo comes later and announces itself via a change event.</summary>
internal sealed class GameInfo(string key, string name, string[] programs, string[] steam) : INotifyPropertyChanged
{
    private ImageSource? _logo;

    public string Key { get; } = key;
    public string Name { get; } = name;
    public string[] Programs { get; } = programs;  // "game.exe" or "folder/game.exe"
    public string[] Steam { get; } = steam;

    /// <summary>Icon of the installed game; null if it is not on this computer.</summary>
    public ImageSource? Logo
    {
        get => _logo;
        set
        {
            _logo = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Logo)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => Name;  // screen readers

    /// <summary>Also finds a game by its short name or program file: "gta", "cod".</summary>
    public bool Matches(string query) =>
        CultureInfo.CurrentCulture.CompareInfo.IndexOf(Name, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols) >= 0
        || Key.StartsWith(query, StringComparison.OrdinalIgnoreCase)
        || Programs.Any(p => p[(p.IndexOf('/') + 1)..].StartsWith(query, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The list of games for the gallery: the one built in or the newer one the recorder has fetched (key "gameList").
/// Which clip belongs to which game is decided by the recorder (src/app/Games.cpp) or by the user. See docs/GAMES.md
/// </summary>
internal sealed class GameStore
{
    private const int LogoSize = 64;

    private Dictionary<string, GameInfo> _byKey = [];
    private int _version;
    private readonly HashSet<string> _looked = [];  // searched for a logo since the program started

    /// <summary>All games, sorted by name.</summary>
    public IReadOnlyList<GameInfo> All { get; private set; } = [];

    public GameStore()
    {
        using var stream = typeof(GameStore).Assembly.GetManifestResourceStream("games.txt")!;
        using var reader = new StreamReader(stream);
        Take(reader.ReadToEnd());
        LookForNewer();
    }

    public GameInfo? ByKey(string? key) => key is { Length: > 0 } ? _byKey.GetValueOrDefault(key) : null;

    /// <summary>By the hash the recorder reports (App::QueryGame): FNV-1a of the key.</summary>
    public GameInfo? ByHash(uint hash) => All.FirstOrDefault(g => g.Key.Aggregate(2166136261u, (h, c) => (h ^ (byte)c) * 16777619u) == hash);

    /// <summary>The recorder may have fetched a newer list. true: it applies now.</summary>
    public bool LookForNewer()
    {
        try
        {
            return Db.Get("gameList") is { } json && JsonNode.Parse(json) is JsonObject stored && stored.Get("version", 0) > _version && Take(stored.Get("text", ""));
        }
        catch (Exception ex) when (ex is DbException or System.Text.Json.JsonException)
        {
            DebugLog.Write("WARN", "Game list not readable: " + DebugLog.Msg(ex));
            return false;
        }
    }

    /// <summary>The same rules as GameList::Parse in the recorder: what is not understood is skipped.</summary>
    private bool Take(string text)
    {
        int version = 0;
        var games = new Dictionary<string, GameInfo>();
        static string[] Parts(string s) => s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("version ", StringComparison.Ordinal)) _ = int.TryParse(line[8..], NumberStyles.Integer, CultureInfo.InvariantCulture, out version);
            string[] columns = line.Split('|', StringSplitOptions.TrimEntries);
            if (line.StartsWith('#') || columns.Length < 3 || columns[0] is "" or "-" || columns[1].Length == 0) continue;
            var game = new GameInfo(columns[0], columns[1], Parts(columns[2]), columns.Length > 3 ? Parts(columns[3]) : []);
            if (_byKey.TryGetValue(game.Key, out var before)) game.Logo = before.Logo;
            games.TryAdd(game.Key, game);
        }
        if (version <= _version || games.Count == 0) return false;
        _version = version;
        _byKey = games;
        All = games.Values.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        _looked.Clear();
        return true;
    }

    // ------------------------------------------------------------------ logos

    /// <summary>Loads the logos of these games in the background: from the database, otherwise from the installed game.</summary>
    public async Task LoadLogosAsync(IEnumerable<GameInfo> games)
    {
        foreach (var game in games.Where(g => g.Logo == null && _looked.Add(g.Key)).ToList())
            if (await Task.Run(() => FindLogo(game)) is { } logo) game.Logo = logo;
    }

    /// <summary>The recorder saw the game running: now its program file is known, so a missing logo is worth another look.</summary>
    public void LookAgain(string key) => _looked.Remove(key);

    private static BitmapSource? FindLogo(GameInfo game)
    {
        try
        {
            string icon = "", program = "";
            Db.Query("SELECT icon, program FROM games WHERE game_id = ?", r => (icon, program) = (r.Text(0), r.Text(1)), game.Key);
            if (icon.Length > 0) return Decode(icon);
            string? file = File.Exists(program) ? program : InstalledGames.Find(game);
            if (file == null || ReadIcon(file) is not { } logo) return null;
            Db.Exec("UPDATE games SET icon = ? WHERE game_id = ?", Encode(logo), game.Key);
            DebugLog.Write("GALLERY", $"Logo of {game.Key} taken from {Path.GetFileName(file)}");
            return logo;
        }
        catch (Exception ex)  // catch everything: a missing logo must not stop the gallery
        {
            DebugLog.Write("WARN", $"Logo of {game.Key} failed: {DebugLog.Msg(ex)}");
            return null;
        }
    }

    private static BitmapSource Decode(string base64)
    {
        var frame = BitmapFrame.Create(new MemoryStream(Convert.FromBase64String(base64)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        frame.Freeze();
        return frame;
    }

    private static string Encode(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return Convert.ToBase64String(stream.ToArray());
    }

    private static BitmapSource? ReadIcon(string path)
    {
        var icons = new IntPtr[1];
        if (PrivateExtractIcons(path, 0, LogoSize, LogoSize, icons, null, 1, 0) is 0 or uint.MaxValue || icons[0] == IntPtr.Zero) return null;
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally
        {
            DestroyIcon(icons[0]);
        }
    }

    [DllImport("user32.dll", EntryPoint = "PrivateExtractIconsW", CharSet = CharSet.Unicode)] private static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, uint[]? ids, uint count, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}

/// <summary>Where is a game installed? Only for its logo: Steam's notes and Windows' list of installed programs.</summary>
internal static class InstalledGames
{
    public static string? Find(GameInfo game)
    {
        foreach (string folder in Folders(game))
            foreach (string program in game.Programs)
                if (Search(folder, program) is { } file) return file;
        return null;
    }

    private static IEnumerable<string> Folders(GameInfo game)
    {
        foreach (string library in SteamLibraries())
            foreach (string number in game.Steam)
            {
                string note = Path.Combine(library, "steamapps", $"appmanifest_{number}.acf");
                if (File.Exists(note) && Regex.Match(File.ReadAllText(note), "\"installdir\"\\s+\"([^\"]+)\"") is { Success: true } m)
                    yield return Path.Combine(library, "steamapps", "common", m.Groups[1].Value);
            }
        string wanted = Plain(game.Name);
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Registry64) })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var list = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            foreach (string name in list?.GetSubKeyNames() ?? [])
            {
                using var entry = list!.OpenSubKey(name);
                if (entry?.GetValue("DisplayName") is string title && Plain(title).StartsWith(wanted, StringComparison.Ordinal)
                    && entry.GetValue("InstallLocation") is string { Length: > 3 } folder) yield return folder.Trim('"');
            }
        }
    }

    private static IEnumerable<string> SteamLibraries()
    {
        using var steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        if (steam?.GetValue("SteamPath") is not string home) yield break;
        yield return home;
        string list = Path.Combine(home, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(list)) yield break;
        foreach (Match m in Regex.Matches(File.ReadAllText(list), "\"path\"\\s+\"([^\"]+)\"")) yield return m.Groups[1].Value.Replace(@"\\", @"\");
    }

    /// <summary>The program file is at most a few folders deep; game data below that is not worth the time.</summary>
    private static string? Search(string folder, string program)
    {
        if (!Directory.Exists(folder)) return null;
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true };
        return Directory.EnumerateFiles(folder, program[(program.IndexOf('/') + 1)..], options).FirstOrDefault();
    }

    private static string Plain(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();
}

/// <summary>
/// The small logo in front of the name of a game. Without a logo it takes no space, or shows the first letters of the name (Letters).
/// </summary>
internal sealed class GameLogo : FrameworkElement
{
    private static readonly Color[] Tones = [Color.FromRgb(0x3D, 0x6B, 0x4F), Color.FromRgb(0x5B, 0x4B, 0x7A), Color.FromRgb(0x7A, 0x5A, 0x3A), Color.FromRgb(0x3A, 0x5F, 0x7A), Color.FromRgb(0x7A, 0x44, 0x4F), Color.FromRgb(0x4F, 0x55, 0x60)];

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source), typeof(ImageSource), typeof(GameLogo),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LettersProperty = DependencyProperty.Register(nameof(Letters), typeof(string), typeof(GameLogo),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public ImageSource? Source { get => (ImageSource?)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    /// <summary>Name of the game, if its first letters should stand in for a missing logo.</summary>
    public string? Letters { get => (string?)GetValue(LettersProperty); set => SetValue(LettersProperty, value); }

    public double Size { get; set; } = 16;
    public double Gap { get; set; } = 6;

    public GameLogo() => RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

    private bool IsEmpty => Source == null && string.IsNullOrEmpty(Letters);

    protected override Size MeasureOverride(Size available) => IsEmpty ? new Size() : new Size(Size + Gap, Size);

    protected override void OnRender(DrawingContext dc)
    {
        if (IsEmpty) return;
        var area = new Rect(0, (ActualHeight - Size) / 2, Size, Size);
        double radius = Size / 4.5;
        if (Source is { } logo)
        {
            dc.PushClip(new RectangleGeometry(area, radius, radius));
            dc.DrawImage(logo, area);
            dc.Pop();
            return;
        }
        string name = Letters!;
        int sum = name.Aggregate(0, (n, c) => (n * 31 + c) & 0xFFFFFF);
        dc.DrawRoundedRectangle(new SolidColorBrush(Tones[sum % Tones.Length]), null, area, radius, radius);
        string letters = string.Concat(name.Where(char.IsLetterOrDigit).Take(2)).ToUpper(CultureInfo.CurrentCulture);
        var text = new FormattedText(letters, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface((FontFamily)Application.Current.FindResource("UiFont"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), Size * 0.42, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(text, new Point(area.X + (Size - text.Width) / 2, area.Y + (Size - text.Height) / 2));
    }
}
