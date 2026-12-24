// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WrenClip.Settings;

/// <summary>Paths and helper commands of the C++ core.</summary>
internal static class Core
{
    /// <summary>Settings and everything about the clips, see Db.</summary>
    public static string DatabaseFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WrenClip", "wrenclip.db");

    public static string LocalDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WrenClip");

    public static string LogFile => Path.Combine(LocalDir, "logs", "wrenclip.log");
    /// <summary>Short-lived work files.</summary>
    public static string TempDir => Path.Combine(LocalDir, "temp");

    /// <summary>
    /// The recorder creates the database. If the UI exceptionally runs before it, it triggers that here. If it fails,
    /// it starts anyway: with default values and a message.
    /// </summary>
    public static void PrepareDatabase()
    {
        if (Db.Ready()) return;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Exe, "--migrate") { UseShellExecute = false, CreateNoWindow = true });
            p?.WaitForExit(120_000);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("ERROR", "Database cannot be prepared: " + e.Message);
        }
    }

    public static string DefaultVideoDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "WrenClip");

    /// <summary>Screenshots and still frames: Pictures\WrenClip, like paths::ScreenshotDir in the core.</summary>
    public static string ScreenshotDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "WrenClip");

    /// <summary>Program folder, one level above the GUI.</summary>
    public static string AppDir => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));

    /// <summary>Main process: starts the recorder and brings it back after a failure.</summary>
    public static string MainExe => Path.Combine(AppDir, "wrenclip.exe");

    /// <summary>The recorder. All parts of WrenClip are called wrenclip.exe and differ only in the folder.</summary>
    public static string Exe
    {
        get
        {
            string recorder = Path.Combine(AppDir, "recorder", "wrenclip.exe");
            if (File.Exists(recorder)) return recorder;
            string parent = MainExe;
            string here = Path.Combine(AppContext.BaseDirectory, "wrenclip.exe");
            bool self = string.Equals(here, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
            return File.Exists(parent) || self ? parent : here;
        }
    }

    /// <summary>Runs "wrenclip.exe &lt;args&gt;" and returns (exit code, stdout).</summary>
    public static async Task<(int Code, string Output)> RunAsync(string args, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(Exe, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException(L.T("wrenclip.exe nicht gefunden"));
        string output = await p.StandardOutput.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, output);
    }

    /// <summary>
    /// As above, but with separate arguments (paths with spaces or a trailing \ arrive correctly) and a time limit.
    /// If it expires, the started process is killed and TimeoutException is thrown.
    /// </summary>
    public static async Task<(int Code, string Output)> RunAsync(IEnumerable<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(Exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (string arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException(L.T("wrenclip.exe nicht gefunden"));
        using var limit = new CancellationTokenSource(timeout);
        try
        {
            string output = await p.StandardOutput.ReadToEndAsync(limit.Token);
            await p.WaitForExitAsync(limit.Token);
            return (p.ExitCode, output);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(); }
            catch (Exception) { }  // just exited by itself
            throw new TimeoutException(L.T("wrenclip.exe antwortet nicht."));
        }
    }

    private const string Settings = "settings.";

    /// <summary>All settings, nested by section. Throws if the database is not readable.</summary>
    public static JsonObject LoadConfig()
    {
        var config = new JsonObject();
        Db.Query("SELECT key, value FROM key_values WHERE key > 'settings.' AND key < 'settings/'", r =>
        {
            string key = r.Text(0)[Settings.Length..];
            JsonNode? value;
            try { value = JsonNode.Parse(r.Text(1)); }
            catch (JsonException)
            {
                DebugLog.Write("WARN", $"Setting {key} is damaged, using the default");
                return;
            }
            int dot = key.IndexOf('.');
            if (dot < 0) config[key] = value;
            else config.Section(key[..dot])[key[(dot + 1)..]] = value;
        });
        return config;
    }

    /// <summary>Saves all settings, all or nothing. Only what changed is written; the recorder picks it up immediately.</summary>
    public static void SaveConfig(JsonObject cfg)
    {
        var values = new Dictionary<string, JsonNode?>();
        foreach (var (name, node) in cfg)
        {
            if (node is JsonObject section) foreach (var (key, value) in section) values[$"{Settings}{name}.{key}"] = value;
            else values[Settings + name] = node;
        }
        Db.Write(() =>
        {
            var stored = new Dictionary<string, string>();
            Db.Query("SELECT key, value FROM key_values WHERE key > 'settings.' AND key < 'settings/'", r => stored[r.Text(0)] = r.Text(1));
            foreach (var (key, value) in values)
                if (!stored.TryGetValue(key, out var old) || !Same(old, value))
                    Db.Exec("INSERT OR REPLACE INTO key_values(key, value) VALUES(?, ?)", key, value?.ToJsonString(Db.Relaxed) ?? "null");
            foreach (string key in stored.Keys.Where(k => !values.ContainsKey(k))) Db.Remove(key);
        });
        CoreWindow.RequestReload();
        DebugLog.ConfigChanged();

        static bool Same(string stored, JsonNode? value)
        {
            try { return JsonNode.DeepEquals(JsonNode.Parse(stored), value); }
            catch (JsonException) { return false; }
        }
    }
}

/// <summary>Convenient access to nested JSON values ("video.fps").</summary>
internal static class JsonExt
{
    public static JsonObject Section(this JsonObject root, string name)
    {
        if (root[name] is JsonObject o) return o;
        var n = new JsonObject();
        root[name] = n;
        return n;
    }

    public static T Get<T>(this JsonObject o, string key, T fallback)
    {
        try
        {
            return o[key] is JsonNode n ? n.GetValue<T>() : fallback;
        }
        catch
        {
            return fallback;
        }
    }
}
