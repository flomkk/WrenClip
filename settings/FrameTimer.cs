// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>
/// Tick for playback: in the rhythm of the screen frames (at most 100 times per second) so that bar and playhead glide.
/// A normal timer runs along as a backstop, because Windows does not draw for a covered or minimized window.
/// </summary>
internal sealed class FrameTimer
{
    private const double MinGap = 10;  // ms

    private readonly DispatcherTimer _backup = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private long _last;

    public event EventHandler? Tick;
    public bool IsEnabled { get; private set; }

    public FrameTimer() => _backup.Tick += (_, _) => Beat(90);

    public void Start()
    {
        if (IsEnabled) return;
        IsEnabled = true;
        CompositionTarget.Rendering += OnRendering;
        _backup.Start();
    }

    public void Stop()
    {
        if (!IsEnabled) return;
        IsEnabled = false;
        CompositionTarget.Rendering -= OnRendering;
        _backup.Stop();
    }

    private void OnRendering(object? sender, EventArgs e) => Beat(MinGap);

    private void Beat(double gap)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (System.Diagnostics.Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds < gap) return;
        _last = now;
        Tick?.Invoke(this, EventArgs.Empty);
    }
}
