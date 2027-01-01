// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;

namespace WrenClip.Settings;

// Own names for clips ("Name clip …"). The video file stays unchanged.
public partial class MainWindow
{
    private static readonly ClipLibrary Library = new();
    private readonly ClipNames _clipNames = new(Library);

    /// <summary>After reading the folder: names onto the tiles.</summary>
    private void LoadNames()
    {
        foreach (var row in _allRecordings) row.CustomName = _clipNames.Get(row.FilePath);
    }

    private void OnCardName(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) NameRow(row);
    }

    private void OnPlayerName(object sender, RoutedEventArgs e)
    {
        if (_currentRow is { } row) NameRow(row);
    }

    private void NameRow(RecordingRow row)
    {
        DebugLog.Write("ACTION", $"Clip name requested: {row.FilePath}");
        string? input = AppDialog.Prompt(this, row.CustomName == null ? L.T("Namen geben") : L.T("Namen ändern"),
            L.T("Die Datei bleibt, wie sie ist. Ein leeres Feld entfernt den Namen."), row.DisplayTitle, L.T("Speichern"),
            placeholder: row.AutoTitle, maxLength: ClipNames.MaxLength);
        // The automatic title is in the box for editing; confirmed unchanged it is not an own name
        if (input != null && input.Trim() != row.DisplayTitle) SetClipName(row, input.Trim() == row.AutoTitle ? "" : input);
    }

    private void SetClipName(RecordingRow row, string input)
    {
        _clipNames.Set(row.FilePath, input);
        // The list may have been reloaded while the dialog was open
        string? name = _clipNames.Get(row.FilePath);
        row.CustomName = name;
        foreach (var other in _allRecordings.Where(r => string.Equals(r.Name, row.Name, StringComparison.OrdinalIgnoreCase))) other.CustomName = name;
        if (_currentRow is { } open && string.Equals(open.Name, row.Name, StringComparison.OrdinalIgnoreCase))
        {
            open.CustomName = name;
            NowPlayingTitle.Text = open.DisplayTitle;
            NowPlayingTitle.ToolTip = open.DisplayTitle;
            if (_editFile == open.FilePath) EditTitle.Text = open.DisplayTitle;
        }
        // Search and sorting depend on the name; in the player previous/next keeps its order
        if (PlayerView.IsVisible) _tagsDirty = true;
        else ApplyGalleryFilter();
        ReportNameSaveError();
    }

    private static readonly Regex Number = new(@" \(\d{1,2}\)$", RegexOptions.CultureInvariant);

    /// <summary>File name for a new clip from this one: the same name with the next free number, "Name (2)".</summary>
    private static string NextName(RecordingRow row)
    {
        string start = Number.Replace(row.Title, "");
        var taken = Directory.EnumerateFiles(Path.GetDirectoryName(row.FilePath)!).Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 2; ; i++)
            if (!taken.Contains($"{start} ({i})")) return $"{start} ({i})";
    }

    /// <summary>The new clip takes over the original's own name, with the same number as its file.</summary>
    private void InheritName(RecordingRow source, string target)
    {
        if (_clipNames.Get(source.FilePath) is not { } name) return;
        string number = Number.Match(Path.GetFileNameWithoutExtension(target)).Value, start = Number.Replace(name, "");
        if (start.Length + number.Length > ClipNames.MaxLength) start = ClipNames.Clean(start[..(ClipNames.MaxLength - number.Length - 1)]);
        _clipNames.Set(target, start + number);
    }

    /// <summary>After deleting the original: the edited clip gets its file name, name and star; it already has the tags.</summary>
    private void TakePlace(RecordingRow source, string target, string? title, bool favorite, bool takeFileName)
    {
        string place = Path.Combine(Path.GetDirectoryName(target)!, source.Title + Path.GetExtension(target));
        if (takeFileName && !File.Exists(place))
        {
            try
            {
                File.Move(target, place);
                Library.Renamed(target, place);
                target = place;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DebugLog.Write("WARN", "Edited clip keeps its number: " + DebugLog.Msg(ex));
            }
        }
        Library.Overwrote(target, title, favorite);
        ReportNameSaveError();
    }

    private string _exportName = "";  // suggested name; if the user has changed it, theirs applies

    private void SuggestExportName(RecordingRow row)
    {
        InitExportPresets();
        ExportNameBox.Text = _exportName = KeepOriginal.IsChecked == true || _edit?.Output.Gif == true ? NextName(row) : row.Title;
    }

    private void OnKeepOriginal(object sender, RoutedEventArgs e) => RefreshExportName();

    private void RefreshExportName()
    {
        if (_currentRow is { } row && Editing && ExportNameBox.Text == _exportName) SuggestExportName(row);
    }

    private void ReportNameSaveError()
    {
        if (_clipNames.SaveError is { } error) Fail(L.F("Die Namen konnten nicht gespeichert werden: {0}", error));
    }
}
