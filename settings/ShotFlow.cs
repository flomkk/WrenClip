// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>Section "screenshots" of the settings (like ScreenshotsConfig in the core).</summary>
internal sealed class ShotSettings
{
    public bool Edit = true, Save = true, CopyImage = true, Upload, CopyLink = true, OpenLink;
    public string ImageUploader = "", FileUploader = "", TextUploader = "";

    public static ShotSettings Load()
    {
        try
        {
            return From(Core.LoadConfig().Section("screenshots"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            DebugLog.Write("CONFIG", "Screenshot settings not readable, defaults apply: " + e.GetType().Name);
            return new ShotSettings();
        }
    }

    public static ShotSettings From(JsonObject s) => new()
    {
        Edit = s.Get("edit", true), Save = s.Get("save", true), CopyImage = s.Get("copyImage", true), Upload = s.Get("upload", false),
        CopyLink = s.Get("copyLink", true), OpenLink = s.Get("openLink", false),
        ImageUploader = s.Get("imageUploader", ""), FileUploader = s.Get("fileUploader", ""), TextUploader = s.Get("textUploader", ""),
    };
}

/// <summary>What happens after a capture: edit, save, copy, upload, share the link.</summary>
internal static class ShotFlow
{
    public static async Task RunAsync(BitmapSource image, string? source)
    {
        var settings = ShotSettings.Load();
        if (settings.Edit)
        {
            var editor = new ImageEditorWindow(image, "Screenshot", Find(settings.ImageUploader) != null);
            editor.ShowDialog();
            if (editor.Result.Outcome == EditorOutcome.Cancelled) return;
            image = editor.Result.Image ?? image;
            if (editor.Result.Outcome == EditorOutcome.Upload) settings.Upload = true;
        }

        var done = new List<string>();
        var problems = new List<string>();
        string? path = null;
        if (settings.Save)
        {
            try
            {
                path = SaveImage(image, source);
                done.Add(L.T("Gespeichert"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or ExternalException)
            {
                problems.Add(L.F("Speichern fehlgeschlagen: {0}", e.Message));
            }
        }
        if (settings.CopyImage)
        {
            if (await CopyImageAsync(image)) done.Add(L.T("Bild kopiert"));
            else problems.Add(L.T("Das Bild ließ sich nicht in die Zwischenablage kopieren."));
        }

        UploadResult? result = null;
        if (settings.Upload)
        {
            var (uploaded, problem) = await SendAsync(Find(settings.ImageUploader), L.T("Für Bilder ist noch kein Uploader gewählt (Einstellungen, Screenshots)."),
                () => UploadSource.FromBytes(path != null ? Path.GetFileName(path) : FileName(source) + ".png", Png(image)), path, settings);
            result = uploaded;
            if (problem != null)
            {
                // a failed upload must never cost the image
                if (path == null)
                {
                    try { path = SaveImage(image, source); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or ExternalException) { }
                }
                problems.Add(problem + (path != null ? "\n" + L.T("Das Bild ist gespeichert.") : ""));
            }
        }
        Report(done, problems, result, settings);
    }

    /// <summary>Uploads an existing file; images, texts and everything else each have their own uploader.</summary>
    public static async Task UploadFileAsync(string path)
    {
        var settings = ShotSettings.Load();
        string extension = Path.GetExtension(path).ToLowerInvariant();
        bool image = extension is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp";
        bool text = extension is ".txt" or ".log" or ".md";
        string id = image ? settings.ImageUploader : text && settings.TextUploader.Length > 0 ? settings.TextUploader : settings.FileUploader;
        var (result, problem) = await SendAsync(Find(id), L.T("Für diese Art von Datei ist noch kein Uploader gewählt (Einstellungen, Screenshots)."), () =>
        {
            if (!text || id != settings.TextUploader) return UploadSource.FromFile(path);
            if (new FileInfo(path).Length > 4 << 20) throw new UploadException(L.T("Der Text ist zu groß für den Text-Uploader."));
            return UploadSource.FromBytes(Path.GetFileName(path), File.ReadAllBytes(path), File.ReadAllText(path));
        }, path, settings);
        Report([], problem != null ? [problem] : [], result, settings);
    }

    /// <summary>Chosen, readable uploader or null (also for an unknown ID).</summary>
    public static UploaderEntry? Find(string id)
    {
        try
        {
            return UploaderStore.Get(id) is { Item: not null } entry ? entry : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("FILE", "Uploaders not readable: " + e.GetType().Name);
            return null;
        }
    }

    private static async Task<(UploadResult? Result, string? Problem)> SendAsync(UploaderEntry? entry, string missing, Func<UploadSource> source, string? path, ShotSettings settings)
    {
        if (entry?.Item is not { } item) return (null, missing);
        string name = path != null ? Path.GetFileName(path) : "Screenshot";
        try
        {
            UploadSource data = source();
            name = path != null ? Path.GetFileName(path) : data.FileName;
            UploadResult result;
            using (var window = new UploadProgressWindow(L.T("Wird hochgeladen"), entry.Name))
                result = await CustomUploader.UploadAsync(item, data, new UploaderUi.Prompts(), window, window.Token);
            UploadHistory.Add(new UploadRecord(name, entry.Name, result.Url, result.DeletionUrl, "", DateTime.Now));
            if (settings.CopyLink && result.Url.Length > 0 && !await CopyTextAsync(result.Url))
                return (result, L.T("Der Link ließ sich nicht kopieren. Du findest ihn unter „Hochgeladen“."));
            if (settings.OpenLink) OpenLink(result.Url);
            return (result, null);
        }
        catch (OperationCanceledException)
        {
            return (null, L.T("Hochladen abgebrochen."));
        }
        catch (Exception e) when (e is UploadException or IOException or UnauthorizedAccessException or NotSupportedException or ExternalException)
        {
            string message = e is UploadException ? e.Message : L.F("Hochladen fehlgeschlagen: {0}", e.Message);
            UploadHistory.Add(new UploadRecord(name, entry.Name, "", "", message, DateTime.Now));
            return (null, message);
        }
    }

    private static void Report(List<string> done, List<string> problems, UploadResult? result, ShotSettings settings)
    {
        if (result != null) done.Add(settings.CopyLink && result.Url.Length > 0 && problems.Count == 0 ? L.T("Hochgeladen, Link kopiert") : L.T("Hochgeladen"));
        if (problems.Count > 0)
        {
            string title = L.T("Nicht alles hat geklappt"), text = string.Join("\n", problems);
            if (!CoreWindow.Notice("error", title, text)) AppDialog.Notify(UploaderUi.Owner, title, text);
        }
        else if (done.Count > 0)
            CoreWindow.Notice("saved", L.T("Screenshot"), string.Join(", ", done));
    }

    /// <summary>Open only real web addresses: a server must not start a program or a file.</summary>
    public static bool IsWebLink(string link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public static void OpenLink(string link)
    {
        if (!IsWebLink(link)) return;
        try
        {
            using var started = Process.Start(new ProcessStartInfo(new Uri(link).AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            DebugLog.Write("ACTION", "Link could not be opened: " + e.GetType().Name);
        }
    }

    // ------------------------------------------------------------------ Saving

    /// <summary>Name following the output pattern (like MakeFilePath in the core), without extension.</summary>
    public static string FileName(string? source, string? pattern = null)
    {
        if (pattern == null)
        {
            try { pattern = Core.LoadConfig().Section("output").Get("fileNamePattern", ""); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException) { }
        }
        if (string.IsNullOrEmpty(pattern)) pattern = "WrenClip_{type}_{date}_{time}";
        DateTime now = DateTime.Now;
        string program = string.IsNullOrWhiteSpace(source) ? "Desktop" : source.Trim();
        string name = System.Text.RegularExpressions.Regex.Replace(pattern, @"\{([^{}]*)\}", m => m.Groups[1].Value.ToLowerInvariant() switch
        {
            "date" => now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            "time" => now.ToString("HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture),
            "source" or "program" or "programm" => program,
            "type" => "Screenshot",
            _ => m.Value,
        });
        name = new string(name.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        if (name.Length > 150) name = name[..150];
        return name.Length == 0 ? "WrenClip" : name;
    }

    /// <summary>Saves as PNG under Pictures\WrenClip without ever overwriting a file.</summary>
    public static string SaveImage(BitmapSource image, string? source, string? baseName = null, string? folder = null)
    {
        folder ??= Core.ScreenshotDir;
        Directory.CreateDirectory(folder);
        string name = baseName ?? FileName(source);
        byte[] png = Png(image);
        string tmp = Path.Combine(folder, $"{name}.{Guid.NewGuid().ToString("N")[..6]}.shot-tmp.png");
        try
        {
            File.WriteAllBytes(tmp, png);
            for (int i = 1; i < 1000; i++)
            {
                string path = Path.Combine(folder, i == 1 ? name + ".png" : $"{name} ({i}).png");
                if (File.Exists(path)) continue;
                try
                {
                    File.Move(tmp, path);
                    DebugLog.Write("FILE", "Screenshot saved: " + path);
                    return path;
                }
                catch (IOException) when (File.Exists(path)) { }  // just created by someone else: next name
            }
            throw new IOException(L.T("Kein freier Dateiname im Zielordner"));
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public static byte[] Png(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var memory = new MemoryStream();
        encoder.Save(memory);
        return memory.ToArray();
    }

    // ------------------------------------------------------------------ Clipboard

    private static Task<bool> CopyImageAsync(BitmapSource image) => RetryAsync(() =>
    {
        var data = new DataObject();
        data.SetImage(image);
        data.SetData("PNG", new MemoryStream(Png(image)), false);  // keeps transparency
        Clipboard.SetDataObject(data, true);
    });

    public static Task<bool> CopyTextAsync(string text) => RetryAsync(() => Clipboard.SetDataObject(text, true));

    /// <summary>The clipboard is often briefly locked by other programs.</summary>
    private static async Task<bool> RetryAsync(Action write)
    {
        for (int attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                write();
                return true;
            }
            catch (ExternalException)
            {
                await Task.Delay(100);
            }
        }
        DebugLog.Write("ACTION", "Clipboard stayed locked");
        return false;
    }
}
