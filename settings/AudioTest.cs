// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace WrenClip.Settings;

/// <summary>
/// Test recording via the core ("--audio-test"): exactly the same processing as when recording. The files in the temp folder
/// disappear again immediately, the recording stays only in memory.
/// </summary>
internal static class AudioTest
{
    public static async Task<byte[]> RecordAsync(JsonNode audio, int seconds, CancellationToken cancel)
    {
        string stem = Path.Combine(Path.GetTempPath(), $"wrenclip-audiotest-{Environment.ProcessId}-{Guid.NewGuid():N}");
        string json = stem + ".json", wav = stem + ".wav";
        try
        {
            RemoveLeftovers();
            await File.WriteAllTextAsync(json, audio.ToJsonString(), new UTF8Encoding(false), cancel);
            var start = new ProcessStartInfo(Core.Exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (string arg in new[] { "--audio-test", json, wav, seconds.ToString() }) start.ArgumentList.Add(arg);
            using var process = Start(start);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(seconds + 25));
            // Exit right away on cancel, even if the window closes right after
            using var kill = limit.Token.Register(() =>
            {
                try
                {
                    process.Kill();
                    process.WaitForExit(2000);
                    Delete(json);
                    Delete(wav);
                }
                catch (Exception) { }  // just exited by itself
            });
            string error;
            try
            {
                error = await process.StandardError.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new TimeoutException(L.T("WrenClipEncoder.exe antwortet nicht."));
            }
            cancel.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidOperationException(error.Trim().Length > 0 ? error.Trim() : L.F("WrenClipEncoder.exe antwortete nicht (Exitcode {0}).", process.ExitCode));
            if (!File.Exists(wav)) throw new InvalidOperationException(L.T("Der Test hat keine Aufnahme geliefert."));
            return await File.ReadAllBytesAsync(wav, cancel);
        }
        finally
        {
            Delete(json);
            Delete(wav);
        }
    }

    private static Process Start(ProcessStartInfo start)
    {
        try
        {
            return Process.Start(start) ?? throw new InvalidOperationException(L.T("WrenClipEncoder.exe nicht gefunden"));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException(L.T("WrenClipEncoder.exe lässt sich nicht starten."));
        }
    }

    // leftovers of a crashed run; only old ones, so that a second window is not disturbed
    private static void RemoveLeftovers()
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(Path.GetTempPath(), "wrenclip-audiotest-*"))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(10)) Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("WARN", "Audio test file not deleted: " + e.Message);
        }
    }
}
