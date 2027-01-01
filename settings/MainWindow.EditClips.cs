// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace WrenClip.Settings;

// Several clips in one video: adding them from the library or from the PC, and their names, pictures and sound in the timeline.
public partial class MainWindow
{
    private readonly HashSet<string> _addingClips = new(StringComparer.OrdinalIgnoreCase);

    private bool InVideo(string path) => _edit?.Live.Any(s => path.Equals(FileAt(s.Start), StringComparison.OrdinalIgnoreCase)) == true;

    private string ClipTitle(string path) => _allRecordings.FirstOrDefault(r => r.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase))?.DisplayTitle ?? Path.GetFileNameWithoutExtension(path);

    /// <summary>Puts a clip behind the last one of the video.</summary>
    private async void AddClip(string path)
    {
        if (_edit == null || !Editing || !_addingClips.Add(path)) return;
        try
        {
            string? video = _editFile;
            (double Length, int Width, int Height)? facts = null;
            if (path != _currentPath && _edit.Sources.All(s => !s.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            {
                var info = File.Exists(path) ? await LoadFactsAsync(path) : null;
                if (_edit == null || !Editing || _editFile != video) return;
                if (info == null || info["duration"]!.GetValue<double>() < 0.1 || info["width"]!.GetValue<int>() < 2)
                {
                    Fail(L.F("„{0}“ hat kein Bild oder lässt sich nicht öffnen.", ClipTitle(path)));
                    return;
                }
                facts = (info["duration"]!.GetValue<double>(), info["width"]!.GetValue<int>(), info["height"]!.GetValue<int>());
                Timeline.SetMedia(path, ClipTitle(path), WavesOf(info));
            }
            EditSegment? added = null;
            Change(p =>
            {
                var source = path == _currentPath ? null : facts is { } f ? p.AddSource(path, f.Length, f.Width, f.Height) : p.Sources.First(s => s.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                added = p.Append(source);
                return true;
            });
            MergeTracks();
            Timeline.Select(added);
            EdSeekSeq(_edit!.StartOf(added!));
            RefreshLibrary();
            if (facts != null) FillMedia(path);
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Clip not added: " + DebugLog.Msg(ex));
            Fail(L.F("„{0}“ hat kein Bild oder lässt sich nicht öffnen.", ClipTitle(path)));
        }
        finally
        {
            _addingClips.Remove(path);
        }
    }

    /// <summary>Waveform and pictures of a further clip; they arrive later, like those of the first one.</summary>
    private async void FillMedia(string path)
    {
        try
        {
            var film = FilmstripAsync(path, early => Timeline.SetMedia(path, null, null, early, StripCount));
            if (await LoadWaveformAsync(path) is { } info)
            {
                Timeline.SetMedia(path, null, WavesOf(info));
                _duck = null;
                MergeTracks();
            }
            if (await film is { } strip) Timeline.SetMedia(path, null, null, strip, StripCount);
            RefreshLibrary();
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Further clip: " + DebugLog.Msg(ex));  // it stays without pictures or curve
        }
    }

    /// <summary>After opening a draft and after "Undo": clips the timeline does not know yet.</summary>
    private void LoadSources()
    {
        if (_edit == null) return;
        Timeline.ClipName = _currentRow?.DisplayTitle ?? "";
        foreach (var source in _edit.Sources.Where(s => !Timeline.HasMedia(s.Path)))
        {
            Timeline.SetMedia(source.Path, ClipTitle(source.Path), null);
            FillMedia(source.Path);
        }
        MergeTracks();
    }

    private IReadOnlyList<WaveTrack> _ownWaves = [];  // tracks of the clip that was opened

    /// <summary>The timeline has as many tracks as the clip with the most.</summary>
    private void MergeTracks()
    {
        if (_edit == null) return;
        var rows = _ownWaves.ToList();
        foreach (var source in _edit.Sources)
            foreach (var track in Timeline.WavesOf(source.Path).Skip(rows.Count).ToList()) rows.Add(new WaveTrack(track.Name, []));
        if (!rows.SequenceEqual(Timeline.Waves)) Timeline.SetWaves(rows);
        if (_edit.Tracks.Count >= rows.Count) return;
        while (_edit.Tracks.Count < rows.Count) _edit.Tracks.Add(new EditTrack());
        FitTimelineHeight();
        BuildTrackRows();
        LoadInspector();
    }

    /// <summary>Clips that are gone are taken out of a draft. Null if nothing of it is left.</summary>
    private EditProject? WithoutMissing(EditProject draft)
    {
        var gone = draft.Sources.Where(s => !File.Exists(s.Path)).ToList();
        if (gone.Count == 0) return draft;
        draft.Segments.RemoveAll(s => !s.Deleted && draft.SourceAt(s.Start) is { } source && gone.Contains(source));
        draft.Sources.RemoveAll(gone.Contains);
        if (!draft.Live.Any()) return null;
        draft.Normalize();
        draft.KeepInside();
        ShowToast(L.T("Ein Clip dieses Videos ist nicht mehr da und wurde herausgenommen."));
        return draft;
    }

    private void CheckSources(EditProject project)
    {
        foreach (var s in project.Live)
            if (project.SourceAt(s.Start) is { } source && !File.Exists(source.Path)) throw new FileNotFoundException(L.F("„{0}“ ist nicht mehr da.", ClipTitle(source.Path)));
    }

    private void PickClips()
    {
        var dialog = new OpenFileDialog { Title = L.T("Video wählen"), Multiselect = true, Filter = L.T("Videos") + "|" + string.Join(";", EditPicture.VideoFiles.Select(e => "*" + e)) };
        if (dialog.ShowDialog(this) != true) return;
        foreach (string file in dialog.FileNames) AddClip(file);
    }

    private ContextMenu ClipMenu(RecordingRow row)
    {
        var menu = new ContextMenu();
        var add = new MenuItem { Header = L.T("Hinten anfügen") };
        add.Click += (_, _) => AddClip(row.FilePath);
        menu.Items.Add(add);
        if (row.FilePath == _currentPath) return menu;
        var open = new MenuItem { Header = L.T("Stattdessen diesen Clip bearbeiten") };
        open.Click += (_, _) => OpenInEditor(row);
        menu.Items.Add(open);
        return menu;
    }
}
