// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Markup;

namespace WrenClip.Settings;

/// <summary>
/// Language of the UI (setting general.language: "de" → German, anything else → English, as in the core).
/// Principle as with gettext: the German text is in the source code and is also the key, the English version
/// is in Lang.en.json. The language is fixed from program start; after a change the UI restarts itself.
/// Log lines (DebugLog) are always English.
/// </summary>
internal static class Lang
{
    /// <summary>"en" or "de".</summary>
    public static string Current { get; } = Read();

    public static bool IsGerman => Current == "de";

    public static CultureInfo Culture { get; } = CultureInfo.GetCultureInfo(IsGerman ? "de-DE" : "en-US");

    private static readonly Lazy<Dictionary<string, string>> English = new(LoadEnglish);
    private static readonly Lazy<ILookup<string, string>> German = new(() => English.Value.ToLookup(p => p.Value, p => WithoutContext(p.Key)));
    private static readonly HashSet<string> Missing = new();

    /// <summary>Windows display language if there is a translation for it, otherwise English. Same rule as in the core and the installer.</summary>
    public static string SystemDefault => (GetUserDefaultUILanguage() & 0x3FF) == 0x07 ? "de" : "en";

    /// <summary>Map the configuration value to an available language; without an entry the Windows one applies.</summary>
    public static string Normalize(string? code) => string.IsNullOrEmpty(code) ? SystemDefault : code == "de" ? "de" : "en";

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();

    private static string Read()
    {
        try
        {
            return Normalize(Core.LoadConfig().Section("general").Get("language", ""));
        }
        catch
        {
            return SystemDefault;  // settings not readable: the main window points that out
        }
    }

    private static Dictionary<string, string> LoadEnglish()
    {
        using Stream stream = typeof(Lang).Assembly.GetManifestResourceStream("Lang.en.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    /// <summary>Numbers, date and WPF's own texts (e.g. "Cut" in a text field) in the chosen language. Call before the first window.</summary>
    public static void Initialize()
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = Culture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = Culture;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(Culture.IetfLanguageTag)));
    }

    /// <summary>"Teilen##Schnitt": what follows ## only distinguishes identical German texts and is never shown.</summary>
    private static string WithoutContext(string key) => key.IndexOf("##", StringComparison.Ordinal) is >= 0 and var at ? key[..at] : key;

    public static string Translate(string german)
    {
        if (IsGerman) return WithoutContext(german);
        if (English.Value.TryGetValue(german, out string? text)) return text;
        bool first;
        lock (Missing) first = Missing.Add(german);
        if (first) DebugLog.Write("LANG", $"Translation missing: \"{german}\"");
        return WithoutContext(german);
    }

    private static readonly Lazy<Dictionary<string, string>> ForLogMap = new(() =>
    {
        var map = new Dictionary<string, string>();
        foreach (var pair in English.Value) map[WithoutContext(pair.Key)] = pair.Value;
        return map;
    });

    /// <summary>Text for the log: log lines are always English, even if the UI is German.</summary>
    public static string ForLog(string? text)
    {
        if (text == null) return "";
        if (!IsGerman) return text;
        if (ForLogMap.Value.TryGetValue(text, out string? exact)) return exact;
        lock (Remembered)
            if (Remembered.TryGetValue(text, out string? known)) return known;
        lock (Notes)
            foreach (var note in Notes)
                if (text.Contains(note.Key, StringComparison.Ordinal)) text = text.Replace(note.Key, note.Value, StringComparison.Ordinal);
        // composed texts (e.g. "Monitor 1 – 2560 × 1440 (main screen)"): replace known parts, longest first
        foreach (var pair in ForLogParts.Value)
            if (text.Contains(pair.Key, StringComparison.Ordinal)) text = text.Replace(pair.Key, pair.Value, StringComparison.Ordinal);
        return text;
    }

    private static readonly Dictionary<string, string> Remembered = new();
    private static readonly Dictionary<string, string> Notes = new();

    /// <summary>Remembers, for a text in the UI language (e.g. an error message from the core), the English version for the log.</summary>
    public static void NoteForLog(string? localized, string? english)
    {
        if (string.IsNullOrEmpty(localized) || string.IsNullOrEmpty(english) || localized == english) return;
        lock (Notes)
        {
            if (Notes.Count > 200) Notes.Clear();
            Notes[localized] = english;
        }
    }

    /// <summary>Remembers, for a German text with placeholders, the English rendering so that the log can translate it exactly.</summary>
    public static void RememberForLog(string german, string rendered, object?[] args)
    {
        if (!English.Value.TryGetValue(german, out string? en)) return;
        try
        {
            string english = string.Format(CultureInfo.InvariantCulture, en, args.Select(a => a is string s ? ForLog(s) : a).ToArray());
            lock (Remembered)
            {
                if (Remembered.Count > 2000) Remembered.Clear();
                Remembered[rendered] = english;
            }
        }
        catch (FormatException)
        {
            // placeholders do not fit: the text then stays untranslated
        }
    }

    private static readonly Lazy<List<KeyValuePair<string, string>>> ForLogParts = new(() =>
        ForLogMap.Value.Where(p => p.Key.Length >= 8 && !p.Key.Contains('{')).OrderByDescending(p => p.Key.Length).ToList());

    /// <summary>The same text in the other language (for the search in the settings) or empty.</summary>
    public static string Other(string text) =>
        IsGerman ? English.Value.GetValueOrDefault(text, "") : string.Join(' ', German.Value[text]);

    /// <summary>"22:59 Uhr" or "10:59 PM".</summary>
    public static string Time(DateTime time) => time.ToString(IsGerman ? "HH:mm 'Uhr'" : "h:mm tt", Culture);

    /// <summary>"22:59" or "10:59 PM", where it is clear that it is a time.</summary>
    public static string Clock(DateTime time) => time.ToString(IsGerman ? "HH:mm" : "h:mm tt", Culture);

    /// <summary>"22:59:07" or "10:59:07 PM".</summary>
    public static string TimeWithSeconds(DateTime time) => time.ToString(IsGerman ? "HH:mm:ss" : "h:mm:ss tt", Culture);

    /// <summary>"21. Dezember" or "December 21", from other years with the year.</summary>
    public static string Day(DateTime day) =>
        day.ToString((IsGerman ? "d. MMMM" : "MMMM d") + (day.Year == DateTime.Today.Year ? "" : IsGerman ? " yyyy" : ", yyyy"), Culture);

    /// <summary>"Heute", "Gestern", "21.12." or "Dec 21".</summary>
    public static string ShortDay(DateTime day) =>
        day.Date == DateTime.Today ? L.T("Heute") : day.Date == DateTime.Today.AddDays(-1) ? L.T("Gestern") : day.ToString(IsGerman ? "d.M." : "MMM d", Culture);

    /// <summary>"13.11.2026" or "Nov 13, 2026".</summary>
    public static string Date(DateTime date) => date.ToString(IsGerman ? "dd.MM.yyyy" : "MMM d, yyyy", Culture);
}

/// <summary>Short form for the source code: L.T("Speichern"), L.F("Spur {0}: {1}", nummer, name).</summary>
internal static class L
{
    public static string T(string german) => Lang.Translate(german);

    public static string F(string german, params object?[] args)
    {
        string text = string.Format(Lang.Culture, Lang.Translate(german), args);
        if (Lang.IsGerman) Lang.RememberForLog(german, text, args);
        return text;
    }
}

/// <summary>Translated text in XAML: Content="{local:T 'Speichern'}".</summary>
[MarkupExtensionReturnType(typeof(string))]
internal sealed class TExtension(string german) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(german);
}
