// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;

namespace WrenClip.Settings;

/// <summary>A reported security vulnerability. The texts come from the vendor and are shown only as plain text.</summary>
internal sealed record Vulnerability(string Id, string Severity, string Summary, string Affected, string Fixed, string Url);

/// <summary>WrenClip, driver or sensor modules, as the recorder stores them in the database (docs\UPDATES.md).</summary>
internal sealed class UpdatePart
{
    public string Fixed = "";  // WrenClip: newest version that closes a security vulnerability
    public string Installed = "", Available = "", Url = "", Sha256 = "", Signature = "", Page = "", Published = "";
    public string Since = "";  // when the installed version came out
    public long Size;
    public bool HasSource;
    public bool Beta;  // WrenClip: a version that is still being tested
    public string Stable = "";  // WrenClip: the newest finished version
    public List<string> Notes = new();
    public List<Vulnerability> Security = new();

    public static UpdatePart From(JsonNode? node)
    {
        var part = new UpdatePart();
        if (node is not JsonObject o) return part;
        part.Installed = o.Get("installed", "");
        part.Available = o.Get("available", "");
        if (o["security"] is JsonValue) part.Fixed = o.Get("security", "");
        part.Url = o.Get("url", "");
        part.Sha256 = o.Get("sha256", "");
        part.Signature = o.Get("signature", "");
        part.Page = o.Get("page", "");
        part.Published = o.Get("published", "");
        part.Size = o.Get("size", 0L);
        part.HasSource = o.Get("hasSource", false);
        part.Beta = o.Get("beta", false);
        part.Stable = o.Get("stable", "");
        // WrenClip: {"de": [...], "en": [...]}, driver and modules: a text from the vendor
        if (o["notes"] is JsonObject notes)
            part.Notes = ((notes[Lang.Current] ?? notes["en"]) as JsonArray)?.OfType<JsonValue>().Select(v => v.ToString()).ToList() ?? new();
        else if (o["notes"] is JsonValue text)
            part.Notes = text.ToString().Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.TrimStart('#', ' ')).Where(line => line.Length > 0).ToList();  // Markdown headings without the hashes
        if (o["security"] is JsonArray list)
            part.Security = list.OfType<JsonObject>().Select(v => new Vulnerability(v.Get("id", ""), v.Get("severity", ""),
                v.Get("summary", ""), v.Get("affected", ""), v.Get("fixed", ""), v.Get("url", ""))).ToList();
        return part;
    }
}

internal sealed class UpdateState
{
    public DateTime? Checked;
    public DateTime? AskAgain, PartsAgain;  // no requests until then ("wait"): for WrenClip, for driver and modules
    public string Error = "";
    public bool Paused;
    public UpdatePart App = new(), Driver = new(), Modules = new();

    /// <summary>null = never checked. An unreadable state throws, then the previous state stays.</summary>
    public static UpdateState? Read()
    {
        if (Db.Get("updates") is not { } text) return null;
        var o = JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException();
        long seconds = o.Get("checked", 0L);
        DateTime? Wait(string host) => (o["wait"] as JsonObject)?.Get(host, 0L) is > 0 and < 253402300800 and var until ? DateTimeOffset.FromUnixTimeSeconds(until).LocalDateTime : null;
        DateTime? api = Wait("api.github.com"), nvd = Wait("services.nvd.nist.gov");
        var state = new UpdateState
        {
            AskAgain = Wait("github.com"),
            PartsAgain = api > nvd || nvd == null ? api : nvd,
            Checked = seconds is > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime : null,
            Error = o.Get("error", ""),
            Paused = o.Get("paused", false),
            App = UpdatePart.From(o["app"]),
            Driver = UpdatePart.From(o["driver"]),
            Modules = UpdatePart.From(o["modules"]),
        };
        // The date only counts for the version it belongs to: right after an update the state is still from before it
        string Since(string key, UpdatePart part, string installed) =>
            (o["released"] as JsonObject)?[key] is JsonObject known && installed.Length > 0 && known.Get("version", "") == installed ? known.Get("date", "")
            : installed.Length > 0 && part.Available == installed ? part.Published : "";
        state.App.Since = Since("app", state.App, AppInfo.Version);
        state.Driver.Since = Since("driver", state.Driver, state.Driver.Installed);
        state.Modules.Since = Since("modules", state.Modules, state.Modules.Installed);
        return state;
    }

    /// <summary>After an update the file may still name the old state: then the running version counts.</summary>
    public string AppInstalled => IsNewer(App.Installed, AppInfo.Version) ? App.Installed : AppInfo.Version;

    /// <summary>Signed up for beta updates; otherwise a beta that is already known stays unmentioned.</summary>
    public bool TakesBeta;
    /// <summary>The running version itself is a beta. Right after an update the result is still from before it: then it counts what was offered.</summary>
    public bool IsBeta => App.Installed == AppInfo.Version ? App.Stable.Length > 0 && IsNewer(AppInfo.Version, App.Stable)
        : App.Beta && App.Available == AppInfo.Version;
    /// <summary>"0.7.0" or "0.7.0 (Beta)": the version on offer.</summary>
    public string Offered => App.Available + (App.Beta ? " (Beta)" : "");
    /// <summary>Just signed off while a beta was on offer, but there is a newer finished version too: the check after saving fetches it.</summary>
    public bool StableWaits => !TakesBeta && App.Beta && IsNewer(App.Stable, AppInstalled);

    public bool AppUpdate => App.HasSource && (TakesBeta || !App.Beta) && App.Url.Length > 0 && IsNewer(App.Available, AppInstalled);
    public bool DriverUpdate => Driver.Installed.Length > 0 && IsNewer(Driver.Available, Driver.Installed);
    public bool ModulesUpdate => Modules.Installed.Length > 0 && IsNewer(Modules.Available, Modules.Installed);
    public bool Vulnerable => Driver.Security.Count > 0 || Modules.Security.Count > 0;
    /// <summary>The update closes a gap in the running version (like ClosesAppGap in the core).</summary>
    public bool AppSecurity => AppUpdate && IsNewer(App.Fixed, AppInstalled) && !IsNewer(App.Fixed, App.Available);
    /// <summary>For at least one of the gaps there is already a new version.</summary>
    public bool Fixable => AppSecurity || Driver.Security.Count > 0 && DriverUpdate || Modules.Security.Count > 0 && ModulesUpdate;
    public bool HasNews => AppUpdate || DriverUpdate || ModulesUpdate;

    /// <summary>Version comparison number by number; anything that is not a version does not count as newer.</summary>
    public static bool IsNewer(string candidate, string than) =>
        Numbers(candidate) is { } a && Numbers(than) is { } b && a.CompareTo(b) > 0;

    private static Version? Numbers(string text)
    {
        text = text.TrimStart('v', 'V');
        if (!text.Contains('.')) text += ".0";
        return Version.TryParse(text, out Version? v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision)) : null;
    }
}

/// <summary>Dot on a page of the settings (style SettingsTabs): green, red for a security vulnerability (Alert).</summary>
public static class TabDot
{
    public static readonly DependencyProperty ShowProperty =
        DependencyProperty.RegisterAttached("Show", typeof(bool), typeof(TabDot), new PropertyMetadata(false));

    public static bool GetShow(DependencyObject element) => (bool)element.GetValue(ShowProperty);
    public static void SetShow(DependencyObject element, bool value) => element.SetValue(ShowProperty, value);

    public static readonly DependencyProperty AlertProperty =
        DependencyProperty.RegisterAttached("Alert", typeof(bool), typeof(TabDot), new PropertyMetadata(false));

    /// <summary>Name of the group above the first page of a group in the settings, otherwise empty.</summary>
    public static readonly DependencyProperty GroupProperty =
        DependencyProperty.RegisterAttached("Group", typeof(string), typeof(TabDot), new PropertyMetadata(""));

    public static string GetGroup(DependencyObject element) => (string)element.GetValue(GroupProperty);
    public static void SetGroup(DependencyObject element, string value) => element.SetValue(GroupProperty, value);

    public static bool GetAlert(DependencyObject element) => (bool)element.GetValue(AlertProperty);
    public static void SetAlert(DependencyObject element, bool value) => element.SetValue(AlertProperty, value);
}
