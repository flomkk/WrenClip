// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace WrenClip.Settings;

internal enum UpdateFailure { NotHttps, NoChecksum, Download, Size, Checksum, Signature, Archive, Write }

internal sealed class UpdateException(UpdateFailure reason, Exception? inner = null) : Exception(reason.ToString(), inner)
{
    public UpdateFailure Reason { get; } = reason;
}

/// <summary>
/// Downloads an update to %LOCALAPPDATA%\WrenClip\updates and verifies it. Returns the open file (shared for reading only):
/// as long as it is open, nobody can swap out the verified file. Starting and verifying can be replaced for tests.
/// </summary>
internal static class UpdateInstaller
{
    private const long MaxDownload = 1L << 30;  // 1 GB
    private const int MaxModule = 8 << 20;      // 8 MB per module
    private static readonly string[] ModuleFiles = ["AMDFamily17.bin", "IntelMSR.bin"];

    public static string Folder => Path.Combine(Core.LocalDir, "updates");

    /// <summary>"WrenClipEncoder.exe --check-updates": 0 checked, 1 no connection.</summary>
    public static Func<Task<int>> CheckNow { get; set; } = async () => (await Core.RunAsync(["--check-updates"], TimeSpan.FromSeconds(90))).Code;

    /// <summary>Starts the verified setup.</summary>
    public static Action<ProcessStartInfo> StartSetup { get; set; } = info =>
    {
        using var process = Process.Start(info);
        DebugLog.Write("UPDATE", $"Setup started, process {process?.Id}. It writes its own log: setup_<date>.log");
    };

    /// <summary>After that the UI exits so that the setup can replace its files.</summary>
    public static Action Quit { get; set; } = () =>
    {
        (Application.Current.MainWindow as MainWindow)?.AllowClose();
        Application.Current.MainWindow?.Close();
        Application.Current.Shutdown();
    };

    /// <summary>Only cleans up files that come from here.</summary>
    public static void Clean()
    {
        if (!Directory.Exists(Folder)) return;
        foreach (string name in new[] { "WrenClip-Setup.exe", "PawnIO_setup.exe", "modules.zip" })
            TryRemove(() => File.Delete(Path.Combine(Folder, name)));
        foreach (string dir in Directory.GetDirectories(Folder, "modules-*"))
            TryRemove(() => Directory.Delete(dir, recursive: true));
    }

    private static void TryRemove(Action remove)
    {
        try { remove(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("UPDATE", "Old download could not be removed: " + DebugLog.Msg(ex));
        }
    }

    /// <summary>Downloads and verifies size, SHA-256 and, for WrenClip (signedVersion), the signature.</summary>
    public static async Task<FileStream> DownloadAsync(UpdatePart part, string fileName, string? signedVersion,
                                                       IProgress<(long Done, long Total)> progress, CancellationToken ct)
    {
        if (part.Sha256.Length != 64) throw new UpdateException(UpdateFailure.NoChecksum);
        if (part.Size > MaxDownload || part.Size < 0 || (signedVersion != null && part.Size == 0)) throw new UpdateException(UpdateFailure.Size);
        string source = Source(part.Url);
        string target = Path.Combine(Folder, fileName);
        FileStream? held = null;
        var clock = Stopwatch.StartNew();
        DebugLog.Write("UPDATE", $"Downloading {fileName} {part.Available}, {part.Size} bytes, from {source.Split('?')[0]}");
        try
        {
            Clean();
            Directory.CreateDirectory(Folder);
            await FetchAsync(source, target, part.Size, progress, ct);
            held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (part.Size > 0 && held.Length != part.Size) throw new UpdateException(UpdateFailure.Size);
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(held, ct)).ToLowerInvariant();
            if (hash != part.Sha256.ToLowerInvariant()) throw new UpdateException(UpdateFailure.Checksum);
            if (signedVersion != null && !SignatureValid(signedVersion, part.Size, hash, part.Signature))
                throw new UpdateException(UpdateFailure.Signature);
            held.Position = 0;
            DebugLog.Write("UPDATE", $"{fileName} is complete and verified after {clock.ElapsedMilliseconds} ms{(signedVersion != null ? ", signature valid" : "")}");
            return held;
        }
        catch (Exception ex)
        {
            held?.Dispose();
            TryRemove(() => File.Delete(target));
            if (ex is UpdateException || ct.IsCancellationRequested) throw;
            throw new UpdateException(ex is HttpRequestException or OperationCanceledException ? UpdateFailure.Download : UpdateFailure.Write, ex);
        }
    }

    /// <summary>https only. A local path is only valid when testing with WRENCLIP_UPDATE_FEED.</summary>
    private static string Source(string url)
    {
        bool testing = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WRENCLIP_UPDATE_FEED"));
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            if (uri.Scheme == Uri.UriSchemeHttps) return url;
            if (testing && uri.IsFile && !uri.IsUnc) return uri.LocalPath;
        }
        throw new UpdateException(UpdateFailure.NotHttps);
    }

    private static async Task FetchAsync(string source, string target, long size, IProgress<(long, long)> progress, CancellationToken ct)
    {
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stalled.CancelAfter(TimeSpan.FromSeconds(60));
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("update-check");
        Stream input;
        HttpResponseMessage? response = null;
        if (source.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
        {
            response = await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, stalled.Token);
            response.EnsureSuccessStatusCode();  // .NET does not follow a redirect from https to http
            if (size == 0) size = response.Content.Headers.ContentLength ?? 0;
            input = await response.Content.ReadAsStreamAsync(stalled.Token);
        }
        else input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);

        using (response)
        await using (input)
        await using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[1 << 16];
            long done = 0, limit = size > 0 ? size : MaxDownload;
            var shown = Stopwatch.StartNew();
            int read;
            while ((read = await input.ReadAsync(buffer, stalled.Token)) > 0)
            {
                stalled.CancelAfter(TimeSpan.FromSeconds(60));  // the time limit applies to stalling, not to the whole download
                done += read;
                if (done > limit) throw new UpdateException(UpdateFailure.Size);
                await output.WriteAsync(buffer.AsMemory(0, read), stalled.Token);
                if (shown.ElapsedMilliseconds < 100) continue;
                progress.Report((done, size));
                shown.Restart();
            }
            progress.Report((done, size));
        }
    }

    public static bool SignatureValid(string version, long size, string sha256, string signature)
    {
        if (UpdateKey.Current.Length == 0 || signature.Length == 0) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(UpdateKey.Current), out _);
            byte[] text = Encoding.UTF8.GetBytes($"WrenClip\n{version}\n{size}\n{sha256.ToLowerInvariant()}");
            return key.VerifyData(text, Convert.FromBase64String(signature), HashAlgorithmName.SHA256,
                                  DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Unpacks only the two expected modules into a new, empty folder; they stay open too.</summary>
    public static (string Folder, List<FileStream> Held) ExtractModules(FileStream zip)
    {
        string dir = Path.Combine(Folder, "modules-" + Guid.NewGuid().ToString("N")[..8]);
        var held = new List<FileStream>();
        try
        {
            Directory.CreateDirectory(dir);
            using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
            foreach (string name in ModuleFiles)
            {
                var entries = archive.Entries.Where(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (entries.Count != 1) throw new UpdateException(UpdateFailure.Archive);
                using var input = entries[0].Open();
                using var data = new MemoryStream();
                var buffer = new byte[1 << 16];
                int read;
                while ((read = input.Read(buffer)) > 0)  // the size given in the ZIP can lie: count along
                {
                    if (data.Length + read > MaxModule) throw new UpdateException(UpdateFailure.Archive);
                    data.Write(buffer, 0, read);
                }
                if (data.Length == 0) throw new UpdateException(UpdateFailure.Archive);
                string file = Path.Combine(dir, name);
                File.WriteAllBytes(file, data.ToArray());
                var open = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                held.Add(open);
                if (!open.Length.Equals(data.Length) || !SHA256.HashData(open).AsSpan().SequenceEqual(SHA256.HashData(data.ToArray())))
                    throw new UpdateException(UpdateFailure.Checksum);
            }
            return (dir, held);
        }
        catch (Exception ex)
        {
            held.ForEach(f => f.Dispose());
            TryRemove(() => Directory.Delete(dir, recursive: true));
            if (ex is UpdateException) throw;
            throw new UpdateException(ex is InvalidDataException ? UpdateFailure.Archive : UpdateFailure.Write, ex);
        }
    }
}
