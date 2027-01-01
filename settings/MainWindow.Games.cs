// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Games of the clips: logo and name on the cards, filter of the gallery, assigning by hand. Data: Games.cs, ClipLibrary.cs
public partial class MainWindow
{
    /// <summary>Entry of the game filter. Key null = all games, "" = no game.</summary>
    private sealed record GameChoice(string? Key, string Name, GameInfo? Game, string Count)
    {
        public override string ToString() => Name + " " + Count;
    }

    private GameStore? _games;
    private string? _gameFilter;
    private bool _fillingGames;
    private bool _gamesDirty;  // changed in the player: filter the gallery again when going back

    private GameStore Games => _games ??= new GameStore();

    /// <summary>Once at startup.</summary>
    private void WireGames()
    {
        Db.Changed += OnGamesMaybeChanged;
        Closed += (_, _) => Db.Changed -= OnGamesMaybeChanged;
        LibraryView.IsVisibleChanged += (_, _) =>
        {
            if (!LibraryView.IsVisible || !_gamesDirty) return;
            _gamesDirty = false;
            Dispatcher.BeginInvoke(() => ApplyGalleryFilter());
        };
    }

    /// <summary>The recorder notes the game shortly after the clip appears.</summary>
    private async void OnGamesMaybeChanged()
    {
        try
        {
            bool newer = Games.LookForNewer();
            if (await Task.Run(Library.Refresh) || newer) LoadGames(true);
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Games not updated: " + DebugLog.Msg(ex));
        }
    }

    /// <summary>Games onto the tiles. refilter: outside of a full reading of the folder.</summary>
    private void LoadGames(bool refilter = false)
    {
        bool changed = false;
        foreach (var row in _allRecordings)
        {
            var game = Games.ByKey(Library.Get(row.FilePath)?.Game);
            if (row.Game == game) continue;
            row.Game = game;
            changed = true;
            if (game is { Logo: null }) Games.LookAgain(game.Key);
        }
        _ = Games.LoadLogosAsync(_allRecordings.Select(r => r.Game).OfType<GameInfo>().Distinct());
        if (!refilter || !changed) return;
        if (LibraryView.IsVisible) ApplyGalleryFilter();
        else _gamesDirty = true;  // Previous/next in the player keeps its order
    }

    // ------------------------------------------------------------------ filter

    private bool InGameFilter(RecordingRow row) => _gameFilter == null || (row.Game?.Key ?? "") == _gameFilter;

    private void OnGameFilter(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingGames || GameBox.SelectedItem is not GameChoice choice) return;
        if (_gameFilter == choice.Key) return;
        _gameFilter = choice.Key;
        ApplyGalleryFilter();
        Motion.Enter(RecordingList, 6, 180);
    }

    /// <summary>Entries with the number of clips after search, favorites and tags. Only there once a clip has a game.</summary>
    private void UpdateGameBox(List<RecordingRow> scope)
    {
        if (_gameFilter is { Length: > 0 } key && !_allRecordings.Any(r => r.Game?.Key == key)) _gameFilter = null;
        var used = _allRecordings.Select(r => r.Game).OfType<GameInfo>().Distinct().OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (used.Count == 0) _gameFilter = null;
        GameBox.Visibility = used.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        string Count(Func<RecordingRow, bool> match) => scope.Count(match).ToString(Lang.Culture);
        var choices = new List<GameChoice> { new(null, L.T("Alle Spiele"), null, Count(_ => true)) };
        choices.AddRange(used.Select(g => new GameChoice(g.Key, g.Name, g, Count(r => r.Game == g))));
        if (_allRecordings.Any(r => r.Game == null)) choices.Add(new("", L.T("Kein Spiel"), null, Count(r => r.Game == null)));
        else if (_gameFilter == "") _gameFilter = null;
        if (GameBox.ItemsSource is List<GameChoice> before && before.SequenceEqual(choices) && (GameBox.SelectedItem as GameChoice)?.Key == _gameFilter) return;
        _fillingGames = true;
        GameBox.ItemsSource = choices;
        GameBox.SelectedItem = choices.First(c => c.Key == _gameFilter);
        _fillingGames = false;
    }

    // ------------------------------------------------------------------ assigning

    private void OnCardGame(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        var rows = _picked.Count > 1 && _picked.Contains(row) ? ShownRows().Where(_picked.Contains).ToList() : [row];
        AssignGame(rows);
    }

    private void OnPlayerGame(object sender, RoutedEventArgs e)
    {
        if (_currentRow is { } row) AssignGame([row]);
    }

    private void AssignGame(List<RecordingRow> rows)
    {
        DebugLog.Write("ACTION", $"Assign game requested: {rows.Count} files");
        var clips = rows.Select(r => Library.Get(r.FilePath)).ToList();
        var now = rows.Select(r => r.Game?.Key ?? "").Distinct().ToList();
        // The decision can apply to the program if all of them come from the same known one
        var programs = clips.Select(c => c?.Program ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        bool known = programs.Count == 1 && programs[0].Length > 0;
        bool open = now.All(k => k.Length == 0) && clips.All(c => c is { GameFixed: false });
        // Nothing is preselected for a clip without a game, unless "no game" was chosen before
        string? current = now.Count > 1 || open ? null : now[0];
        var picker = new GamePicker(Games.All, current, known ? open : null);
        string what = rows.Count == 1 ? L.F("Zu welchem Spiel gehört „{0}“?", rows[0].DisplayTitle) : L.F("Zu welchem Spiel gehören diese {0} Videos?", rows.Count);
        if (known) what += "\n" + L.F("Aufgenommen mit {0}.", Path.GetFileName(programs[0]));
        if (!AppDialog.Pick(this, L.T("Spiel zuordnen"), what, L.T("Übernehmen"), picker)) return;
        Library.SetGame(rows.Select(r => r.FilePath).ToList(), Games.ByKey(picker.Chosen), picker.Always ? programs[0] : null);
        if (Library.SaveError is { } error) Fail(L.F("Das Spiel konnte nicht gespeichert werden: {0}", error));
        LoadGames(true);
    }
}
