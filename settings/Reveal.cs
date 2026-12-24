// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace WrenClip.Settings;

/// <summary>
/// Shows or hides its content with a glide: the space for it grows or shrinks along, so the neighbors move up instead of jumping.
/// FromLeft: the content slides out of the left edge, otherwise out of the right one.
/// </summary>
public sealed class Reveal : Decorator
{
    private static readonly DependencyProperty OpenProperty = DependencyProperty.Register("Open", typeof(double), typeof(Reveal),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsMeasure, (d, _) => ((Reveal)d).OnOpenChanged()));

    private bool _isOpen = true;

    public bool FromLeft { get; set; }

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (value == _isOpen) return;
            _isOpen = value;
            if (value && Child != null) Child.Visibility = Visibility.Visible;
            if (!Motion.Enabled || !IsLoaded || !IsVisible)
            {
                BeginAnimation(OpenProperty, null);
                SetValue(OpenProperty, value ? 1.0 : 0.0);
                OnOpenChanged();
                return;
            }
            // no start value: reversing mid-motion goes back from there
            BeginAnimation(OpenProperty, new DoubleAnimation(value ? 1 : 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = Motion.Out });
        }
    }

    private void OnOpenChanged()
    {
        double open = (double)GetValue(OpenProperty);
        Opacity = open;
        ClipToBounds = open < 1;  // do not clip when open, otherwise the focus frame would be missing
        if (open <= 0 && !_isOpen && Child != null) Child.Visibility = Visibility.Collapsed;  // gone for the Tab key too
    }

    protected override Size MeasureOverride(Size available)
    {
        if (Child == null) return default;
        Child.Measure(new Size(double.PositiveInfinity, available.Height));
        return new Size(Child.DesiredSize.Width * (double)GetValue(OpenProperty), Child.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (Child == null) return size;
        double width = Child.DesiredSize.Width;
        Child.Arrange(new Rect(FromLeft ? Math.Min(0, size.Width - width) : 0, 0, width, size.Height));
        return size;
    }
}
