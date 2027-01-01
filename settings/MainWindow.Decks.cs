// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WrenClip.Settings;

// Players of the edit view. A video of one clip needs only the normal player. Further clips, and the end of a clip that lies under the
// next one, play on up to two more; they only exist while they are needed. The next clip is opened a few seconds ahead and waits at its
// first picture. Backwards and freeze frames have no player: their pictures come from the frame reader of scrubbing, by the clock.
public partial class MainWindow
{
    private sealed class Deck
    {
        public required MediaElement View;
        public required Grid Host, Inner;
        public string? Path;
        public double Offset;
        public bool Opened, Running;
        public TimeSpan? Pending;   // where to go as soon as the file is open
        public TimeSpan Seen;       // last position and when it changed
        public long SeenAt = Stopwatch.GetTimestamp();
        public EditAudio? Audio;    // plays the tracks the player of Windows can't
    }

    private const double OpenAhead = 4;     // seconds before its start the next clip is opened
    private const double StartAhead = 0.1;  // and set going: a player needs a moment until its picture runs

    private Deck? _mainDeck, _front;
    private readonly List<Deck> _moreDecks = [];
    private (EditSegment Segment, Deck Deck)? _ahead, _tail;  // what comes next, and the clip that still runs under the current one
    private readonly HashSet<string> _unplayable = new(StringComparer.OrdinalIgnoreCase);

    private Deck MainDeck => _mainDeck ??= new Deck { View = Player, Host = PlayerHost, Inner = PlayerInner, Opened = true };
    /// <summary>The player that shows the picture.</summary>
    private Deck Front => _front ?? MainDeck;
    private EditAudio? _editAudio => Front.Audio;

    private string? FileOf(Deck deck) => ReferenceEquals(deck, _mainDeck) ? _currentPath : deck.Path;
    private string? FileAt(double source) => _edit?.SourceAt(source)?.Path ?? _currentPath;

    /// <summary>Position of the picture as source time.</summary>
    private double FrontTime => Front.View.Position.TotalSeconds + Front.Offset;

    /// <summary>Gaps, backwards, freeze frames and clips Windows can't play: they run by the clock.</summary>
    private bool ByClock(EditSegment s) => s.Deleted || s.Backwards || s.Freeze || _unplayable.Count > 0 && FileAt(s.Start) is { } file && _unplayable.Contains(file);
    private bool CanTail(EditSegment s) => !ByClock(s);

    private EditSegment? NextOf(EditSegment s) => _edit!.Segments.Skip(_edit.Segments.IndexOf(s) + 1).FirstOrDefault(x => x.InSequence);

    private Deck NewDeck()
    {
        var view = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, ScrubbingEnabled = true, Stretch = Stretch.Uniform, Volume = 0, IsHitTestVisible = false };
        var inner = new Grid { Background = Brushes.Black, ClipToBounds = true };
        inner.Children.Add(view);
        var host = new Grid { IsHitTestVisible = false, Clip = Geometry.Empty };
        host.Children.Add(inner);
        var deck = new Deck { View = view, Host = host, Inner = inner };
        view.MediaOpened += (_, _) =>
        {
            deck.Opened = true;
            if (deck.Pending is { } at) view.Position = at;
            deck.Pending = null;
            if (deck.Running) view.Play();
            if (ReferenceEquals(deck, Front)) _jumpGuard = DateTime.UtcNow.AddMilliseconds(400);
        };
        view.MediaFailed += (_, e) =>
        {
            if (deck.Path is not { } file) return;
            DebugLog.Write("WARN", "Further clip: " + (e.ErrorException == null ? "cannot be played" : DebugLog.Msg(e.ErrorException)));
            if (_unplayable.Add(file)) ShowToast(L.T("Windows kann diesen Clip nicht abspielen. Die Vorschau zeigt nur einzelne Bilder; der Export ist nicht betroffen."));
            if (_ahead?.Deck == deck) _ahead = null;
        };
        PictureStack.Children.Insert(PictureStack.Children.IndexOf(PlayerHost) + 1, host);
        _moreDecks.Add(deck);
        return deck;
    }

    /// <summary>A player for this file that is neither visible nor running underneath; null while all are busy.</summary>
    private Deck? FreeDeck(double source, Deck? avoid = null)
    {
        string? file = FileAt(source);
        var free = _moreDecks.Prepend(MainDeck).Where(d => d != Front && d != avoid && d != _tail?.Deck).ToList();
        var deck = free.FirstOrDefault(d => FileOf(d) == file) ?? free.FirstOrDefault(d => d != MainDeck) ?? (_moreDecks.Count < 2 ? NewDeck() : null);
        if (deck == null || file == null || deck == MainDeck || deck.Path == file) return deck;
        StopDeck(deck);
        deck.Audio?.Dispose();
        (deck.Audio, deck.Opened, deck.Path, deck.Offset) = (null, false, file, _edit?.SourceAt(source)?.Offset ?? 0);
        deck.View.Source = new Uri(file);
        deck.View.Play();  // only after Play/Pause does a Manual player show a picture after seeking
        deck.View.Pause();
        return deck;
    }

    private static void SeekDeck(Deck deck, double source)
    {
        var at = TimeSpan.FromSeconds(Math.Max(0, source - deck.Offset));
        if (deck.Opened) deck.View.Position = at;
        else deck.Pending = at;
    }

    private static void RunDeck(Deck deck)
    {
        deck.Running = true;
        deck.SeenAt = Stopwatch.GetTimestamp();
        if (deck.Opened) deck.View.Play();
    }

    /// <summary>Now and then a player of Windows ignores "Play" shortly after a seek. Whatever should run but stands is started again.</summary>
    private static void KeepRunning(Deck deck)
    {
        if (!deck.Running || !deck.Opened) return;
        var at = deck.View.Position;
        if (at != deck.Seen || deck.View.NaturalDuration is { HasTimeSpan: true } whole && at >= whole.TimeSpan)
        {
            (deck.Seen, deck.SeenAt) = (at, Stopwatch.GetTimestamp());
            return;
        }
        if (Stopwatch.GetElapsedTime(deck.SeenAt).TotalMilliseconds < 180) return;
        DebugLog.Write("VIEW", "Player did not start, once more");
        deck.SeenAt = Stopwatch.GetTimestamp();
        deck.View.Pause();
        deck.View.Position = at + TimeSpan.FromMilliseconds(1);  // only a new position wakes it
        deck.View.Play();
    }

    private static void StopDeck(Deck deck)
    {
        deck.Running = false;
        deck.View.Pause();
        deck.Audio?.Follow(0, 1, false, []);
    }

    private void PutInFront(Deck deck)
    {
        if (deck == Front) return;
        _front = deck;
        foreach (var d in _moreDecks.Prepend(MainDeck))
        {
            d.Host.Clip = d == deck ? null : Geometry.Empty;
            if (d != deck) d.View.Volume = 0;
        }
    }

    private void StopTail()
    {
        if (_tail is not { } tail) return;
        _tail = null;
        tail.Deck.View.Volume = 0;
        StopDeck(tail.Deck);
    }

    /// <summary>The next clip waits at its first picture again, or is no longer needed.</summary>
    private void HoldNext(bool forget)
    {
        if (_ahead is not { } next) return;
        if (next.Deck.Running)
        {
            StopDeck(next.Deck);
            SeekDeck(next.Deck, next.Segment.Start);
        }
        if (forget) _ahead = null;
    }

    /// <summary>The picture at a source time, standing still. Brings the clip it belongs to in front.</summary>
    private void SeekFront(double source)
    {
        StopTail();
        HoldNext(forget: true);
        if (FileOf(Front) != FileAt(source) && FreeDeck(source) is { } deck)
        {
            StopDeck(Front);
            PutInFront(deck);
        }
        SeekDeck(Front, source);
    }

    /// <summary>In time before the end of a segment: open the next clip if it needs a player of its own.</summary>
    private void OpenNext(EditSegment seg, double played)
    {
        double left = (seg.SeqLength - played) / Math.Max(0.1, _shuttle);
        if (_edit == null || left > OpenAhead || NextOf(seg) is not { } next) return;
        if (_ahead is { } ready && ReferenceEquals(ready.Segment, next))
        {
            if (left > StartAhead || ready.Deck.Running || !ready.Deck.Opened) return;
            double speed = Math.Clamp(next.SpeedAt(next.Start) * _shuttle, 0.25, 8);
            if (Math.Abs(ready.Deck.View.SpeedRatio - speed) > 0.01) ready.Deck.View.SpeedRatio = speed;  // setting it again can keep the player from starting
            RunDeck(ready.Deck);
            return;
        }
        if (ByClock(next) || seg.Under <= 0 && FileAt(next.Start) == FileOf(Front) || FreeDeck(next.Start) is not { } deck) return;
        SeekDeck(deck, next.Start);
        _ahead = (next, deck);
        if (NeedsHelper()) OpenAudio(deck);
    }

    /// <summary>On to another segment while playing. under: the one before goes on beneath it.</summary>
    private void GoTo(EditSegment next, EditSegment? under)
    {
        var old = Front;
        var deck = _ahead is { } ready && ReferenceEquals(ready.Segment, next) ? ready.Deck : under == null && FileOf(old) == FileAt(next.Start) ? old : FreeDeck(next.Start) ?? old;
        bool opened = _ahead?.Deck == deck;
        if (opened) _ahead = null;
        else HoldNext(forget: true);
        StopTail();
        if (deck != old)
        {
            if (under != null) _tail = (under, old);
            else StopDeck(old);
            PutInFront(deck);
        }
        if (!opened) SeekDeck(deck, next.Start);
        _jumpClock.Restart();
        _jumpGuard = DateTime.UtcNow.AddMilliseconds(deck == old ? 250 : 500);
        _jumpTo = next.Start;
        RunDeck(deck);
    }

    /// <summary>Playback starts in the middle of an overlap: the clip underneath joins in.</summary>
    private void StartTail()
    {
        if (_tail is { } known)
        {
            RunDeck(known.Deck);
            return;
        }
        if (_edit?.Head is not { Deleted: false } head || ByClock(head) || _edit.Previous(head) is not { Under: > 0.1 } before || !CanTail(before)) return;
        double away = Timeline.SeqPosition - _edit.StartOf(head);
        if (away >= before.Under - 0.1 || FreeDeck(before.Start) is not { } deck) return;
        SeekDeck(deck, before.ToSource(before.SeqLength + away));
        _tail = (before, deck);
        RunDeck(deck);
    }

    /// <summary>How far the head is into an overlap, 0 to 1; null outside.</summary>
    private double? OverlapAt(EditSegment head)
    {
        if (_edit?.Previous(head) is not { Under: > 0 } before) return null;
        double away = Timeline.SeqPosition - _edit.StartOf(head);
        return away >= 0 && away < before.Under ? away / before.Under : null;
    }

    /// <summary>The clip underneath: its speed, its sound going down, its end.</summary>
    private void FollowTail()
    {
        if (_tail is not { } tail || _edit?.Head is not { } head) return;
        if (!ReferenceEquals(_edit.Previous(head), tail.Segment) || OverlapAt(head) is not { } done)
        {
            StopTail();
            return;
        }
        double time = Math.Clamp(tail.Deck.View.Position.TotalSeconds + tail.Deck.Offset, tail.Segment.Start, tail.Segment.End);
        double speed = Math.Clamp(Math.Round(tail.Segment.SpeedAt(time) * 20) / 20 * _shuttle, 0.25, 8);
        if (Math.Abs(tail.Deck.View.SpeedRatio - speed) > 0.01) tail.Deck.View.SpeedRatio = speed;
        PlayTracks(tail.Deck, VolumeBar.Value * tail.Segment.FadeAt(time) * Math.Cos(Math.PI / 2 * done), tail.Segment.Volume);
    }

    /// <summary>Back to the one normal player; the files of the further clips are free again.</summary>
    private void CloseDecks()
    {
        _ahead = _tail = null;
        _unplayable.Clear();
        PutInFront(MainDeck);
        _front = null;
        PlayerHost.Clip = null;
        PictureCut.Effect = null;  // its brush shows a player that is going away
        _tailBrush = null;
        foreach (var deck in _moreDecks)
        {
            deck.Audio?.Dispose();
            deck.Path = null;
            deck.View.Close();
            deck.View.Source = null;
            PictureStack.Children.Remove(deck.Host);
        }
        _moreDecks.Clear();
        MainDeck.Audio?.Dispose();
        MainDeck.Audio = null;
    }

    // ------------------------------------------------------------------ sound

    /// <summary>More than the first track is to be heard: the player of Windows can't do that.</summary>
    private bool NeedsHelper() => AudibleTracks() is var tracks && (tracks.Count > 1 || tracks.Count == 1 && tracks[0] > 0);

    private void OpenAudio(Deck deck)
    {
        if (FileOf(deck) is not { } file || deck.Audio?.FilePath == file) return;
        deck.Audio?.Dispose();
        deck.Audio = null;
        try
        {
            deck.Audio = new EditAudio(file);
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            DebugLog.Write("WARN", "Edit audio: " + DebugLog.Msg(ex));
        }
    }

    /// <summary>Volume of a player: its own first track, or all tracks that are on from the helper.</summary>
    private void PlayTracks(Deck deck, double volume, double segmentGain)
    {
        var tracks = AudibleTracks();
        bool needed = NeedsHelper(), muted = Player.IsMuted;
        double Gain(int track) => Math.Pow(10, (_edit!.Tracks[track].Gain + segmentGain) / 20);
        if (needed) OpenAudio(deck);
        if (deck.Audio is { } audio)
        {
            var gains = new float[_edit!.Tracks.Count];
            if (needed && !muted)
                foreach (int i in tracks) gains[i] = (float)(volume * Gain(i));
            audio.Follow(deck.View.Position.TotalSeconds, deck.View.SpeedRatio, needed && _isPlaying && !_inGap && deck.Opened, gains);
        }
        if (deck.View.IsMuted != muted) deck.View.IsMuted = muted;
        bool own = !(needed && deck.Audio is { Ready: true });
        deck.View.Volume = own && !(_edit!.Tracks.Count > 0 && _edit.IsSilent(_edit.Tracks[0])) ? Math.Clamp(volume * (_edit.Tracks.Count > 0 ? Gain(0) : 1), 0, 1) : 0;
    }

    // ------------------------------------------------------------------ picture of the overlap

    private (Deck Deck, VisualBrush Brush)? _tailBrush;

    /// <summary>What the transition shows as the picture before: the running clip, otherwise its last picture.</summary>
    private Brush? PictureUnder(EditSegment before)
    {
        if (_tail is not { } tail || !ReferenceEquals(tail.Segment, before) || !tail.Deck.Opened) return _before.Picture != null && _before.Key == BeforeKey(before) ? _before.Picture : null;
        if (_tailBrush is not { } known || known.Deck != tail.Deck) _tailBrush = known = (tail.Deck, new VisualBrush(tail.Deck.Inner) { Stretch = Stretch.Fill });
        return known.Brush;
    }

    private (PictureFxEffect? Cut, double Level, bool White) LiveOverlap(EditSegment s, EditSegment before, double away, Rect crop)
    {
        if (PictureUnder(before) is not { } under) return (null, 0, false);
        double done = away / before.Under;
        bool dip = s.Transition is "dipBlack" or "dipWhite";
        var cut = _liveCut ??= new PictureFxEffect();
        cut.Frame(crop, CropArea.VideoAspect);
        if (!ReferenceEquals(cut.Before, under)) cut.Before = under;
        cut.Set(dip || s.Transition == "" ? "dissolve" : s.Transition, dip ? done < 0.5 ? 0 : 1 : done);
        return (cut, dip ? 1 - Math.Abs(done * 2 - 1) : 0, s.Transition == "dipWhite");
    }
}
