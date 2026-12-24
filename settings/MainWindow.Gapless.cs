// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WrenClip.Settings;

// Seamless playback at segment boundaries (Agent 3). A second, invisible player preloads the next source position and keeps it
// ready, paused. At the boundary it is shown in front and keeps playing; meanwhile the main player seeks in the background to the position
// shortly after, paused, and takes over again there (handover). The main player thus remains the source of all other processes.
// Applies only where a jump would be needed. Reverse, still frame and gaps jump as before. OFF by default (little gain, +150–200 MB, errors when closing
// during the handover); LC_GAPLESS=1 switches it on for experiments.
public partial class MainWindow
{
    private static readonly bool GaplessEnabled = Environment.GetEnvironmentVariable("LC_GAPLESS") == "1";
    private const double PrepareAhead = 1.5;       // preloading starts this many seconds before the boundary (source time)
    private const double HandbackAfter = 0.7;      // the second player runs this long until the main player takes over

    private Grid? _bufHost;                        // Wrapper: opacity 0 = invisible (the effects are on the player itself)
    private MediaElement? _buf;
    private string? _bufPath;
    private bool _bufOpened, _bufShowing;
    private TimeSpan? _bufPendingPosition;
    private EditSegment? _bufTarget;               // Segment the second player is prepared for
    private double _bufHandbackAt;
    private double _bufStart;                      // Source time of the segment start at the switch
    private readonly Stopwatch _bufClock = new(), _jumpClock = new();
    private bool _bufMeasured;

    /// <summary>Player that currently shows the picture: the second one during the handover, otherwise the main player.</summary>
    private MediaElement FrontPlayer => _bufShowing && _buf != null ? _buf : Player;

    private void EnsureBuffer()
    {
        if (_buf == null)
        {
            _buf = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, ScrubbingEnabled = true, Stretch = Stretch.Uniform, Volume = 0, IsHitTestVisible = false };
            _buf.MediaOpened += (_, _) =>
            {
                _bufOpened = true;
                if (_bufPendingPosition is { } pos) _buf!.Position = pos;
                _bufPendingPosition = null;
            };
            _buf.MediaFailed += (_, e) =>
            {
                DebugLog.Write("WARN", "Second player: " + (e.ErrorException == null ? "" : DebugLog.Msg(e.ErrorException)));
                ReleaseGapless();
            };
            _bufHost = new Grid { Opacity = 0, IsHitTestVisible = false };
            _bufHost.Children.Add(_buf);
            VideoContent.Children.Insert(VideoContent.Children.IndexOf(Player) + 1, _bufHost);
            ApplyLiveFx();  // Color and motion apply here too
        }
        if (_bufPath != _currentPath && _currentPath != null)
        {
            _bufOpened = false;
            _bufPath = _currentPath;
            _bufTarget = null;
            _buf.Source = new Uri(_currentPath);
            _buf.Play();  // only after Play/Pause does a Manual player show the picture after seeking
            _buf.Pause();
        }
    }

    private void SeekBuffer(double seconds)
    {
        if (_buf == null) return;
        var position = TimeSpan.FromSeconds(seconds);
        if (_bufOpened) _buf.Position = position;
        else _bufPendingPosition = position;
    }

    /// <summary>Does the transition from seg to next need a jump in the video (and can it be prepared)?</summary>
    private bool NeedsJump(EditSegment seg, EditSegment? next) =>
        next is { Deleted: false, Reverse: false, Freeze: false } && !seg.Reverse && !seg.Freeze &&
        (Math.Abs(next.Start - seg.End) > 0.03 || Math.Abs(next.Speed - seg.Speed) > 0.001);

    /// <summary>
    /// From the playback tick: start the next segment in time in the second player. It already plays invisibly and muted before the
    /// boundary and starts far enough before the segment start to arrive there exactly at the boundary (lead time learned from the last transitions).
    /// </summary>
    private void GaplessPrepare(EditSegment seg, double time)
    {
        if (!GaplessEnabled || _edit == null || _bufShowing || _currentPath == null) return;
        var next = _edit.Segments.Skip(_edit.Segments.IndexOf(seg) + 1).FirstOrDefault(x => x.InSequence);
        if (!NeedsJump(seg, next)) return;
        double speed = Math.Max(Player.SpeedRatio, 0.1), remaining = (seg.End - 0.03 * speed - time) / speed;  // Seconds until the switch
        if (remaining > 5) return;
        EnsureBuffer();
        if (ReferenceEquals(_bufTarget, next) || !_bufOpened || remaining > PrepareAhead || remaining < 0.3) return;
        double nextSpeed = Math.Clamp(Math.Round(next!.SpeedAt(next.Start) * 20) / 20 * _shuttle, 0.25, 8);
        double startAt = next.Start - (remaining - _bufLatency) * nextSpeed;
        if (startAt < 0) return;
        _buf!.SpeedRatio = nextSpeed;
        _buf.Volume = 0;
        _buf.IsMuted = Player.IsMuted;
        _buf.Position = TimeSpan.FromSeconds(startAt);
        _buf.Play();
        _bufTarget = next;
    }

    /// <summary>At the boundary: switch if the second player is running at the right position. false = jump as before.</summary>
    private bool GaplessSwap(EditSegment seg)
    {
        if (!GaplessEnabled || _edit == null || _buf == null || !_bufOpened || _bufShowing) return false;
        var next = _edit.Segments.Skip(_edit.Segments.IndexOf(seg) + 1).FirstOrDefault(x => x.InSequence);
        if (!ReferenceEquals(next, _bufTarget) || !NeedsJump(seg, next)) return false;
        double sp = Math.Max(_buf.SpeedRatio, 0.1), error = _buf.Position.TotalSeconds - next!.Start;
        _bufLatency = Math.Clamp(_bufLatency - error / sp, 0.05, 1.2);  // learns for the next transition
        if (Math.Abs(error) > 0.15)
        {
            DebugLog.Write("VIEW", $"Cut boundary: second player was off by {error * 1000:0} ms, jumping as before");
            _buf.Pause();
            _bufTarget = null;
            return false;
        }
        double seqEnd = _edit.StartOf(seg) + seg.OutputLength;
        _bufStart = next.Start;
        _bufMeasured = false;
        _bufClock.Restart();
        _bufShowing = true;
        _bufHost!.Opacity = 1;
        _handbackAttempts = 0;
        // The main player runs invisibly and muted to the handover position and takes over again there
        _bufHandbackAt = next.End - 0.4 > next.Start + HandbackAfter * sp ? next.Start + HandbackAfter * sp : double.MaxValue;
        if (_bufHandbackAt < double.MaxValue) SeekMainForHandback(_bufHandbackAt, sp);
        ShowSeq(seqEnd + 1e-4);  // ApplyPreview passes the volume on to the second player
        return true;
    }

    private void SeekMainForHandback(double handbackAt, double speed)
    {
        Player.Position = TimeSpan.FromSeconds(Math.Max(0, handbackAt - _mainLatency * speed));
        Player.Play();
    }

    /// <summary>Passes the volume on to the second player at the switch; the main player stays muted. Called from ApplyPreview.</summary>
    private void GaplessMirrorVolume()
    {
        if (!_bufShowing || _buf == null) return;
        _buf.Volume = Player.Volume;
        _buf.IsMuted = Player.IsMuted;
        _buf.SpeedRatio = Player.SpeedRatio;
        Player.Volume = 0;
    }

    private double _bufLatency = 0.25, _mainLatency = 0.25;  // Lead time of the players in seconds (is learned)
    private int _handbackAttempts;

    /// <summary>While the second player is in front: show the position, hand back to the main player or abort.</summary>
    private void GaplessFront()
    {
        if (_buf == null || _edit == null || _bufTarget is not { } seg) return;
        double t = _buf.Position.TotalSeconds, sp = Math.Max(_buf.SpeedRatio, 0.1);
        if (!_bufMeasured && t > _bufStart + 0.015)
        {
            _bufMeasured = true;
            DebugLog.Write("VIEW", $"Cut boundary seamless: {_bufClock.ElapsedMilliseconds} ms until the new segment played");
        }
        if (t >= _bufHandbackAt)
        {
            double error = Player.Position.TotalSeconds - t;  // Main player against the second one
            _mainLatency = Math.Clamp(_mainLatency - error / sp, 0.05, 1.2);
            if (Math.Abs(error) <= 0.07)
            {
                DebugLog.Write("VIEW", $"Cut boundary: handover to the main player, offset {error * 1000:0} ms");
                EndGapless(keepPosition: false);
                return;
            }
            if (_handbackAttempts++ < 2 && seg.End - t > 1.2)  // start again, with the learned lead time
            {
                _bufHandbackAt = t + HandbackAfter * sp;
                SeekMainForHandback(_bufHandbackAt, sp);
            }
            else
            {
                EndGapless(keepPosition: true);  // Handover failed: carry on with a jump as before
                return;
            }
        }
        if (t >= seg.End - 0.03 * sp)
        {
            EndGapless(keepPosition: true);  // segment too short: the main player jumps as before
            NextSegment(seg);
            return;
        }
        ShowSeq(_edit.StartOf(seg) + seg.PlayOutput(Math.Clamp(t, seg.Start, seg.End)));
        Timeline.Follow();
    }

    /// <summary>Hide and stop the second player again. keepPosition: the main player catches up to its position.</summary>
    private void EndGapless(bool keepPosition)
    {
        if (_buf == null) return;
        bool wasShowing = _bufShowing;
        _bufShowing = false;
        _bufHost!.Opacity = 0;
        _buf.Volume = 0;
        _buf.Pause();
        if (wasShowing && keepPosition) Player.Position = _buf.Position;
        _bufTarget = null;
    }

    /// <summary>On leaving the edit view: release the file (the second player otherwise keeps a video open).</summary>
    private void ReleaseGapless()
    {
        if (_buf == null) return;
        _bufShowing = false;
        _bufTarget = null;
        _bufOpened = false;
        _bufPath = null;
        _buf.Close();
        _buf.Source = null;
        if (_bufHost != null) VideoContent.Children.Remove(_bufHost);
        _bufHost = null;
        _buf = null;
    }
}
