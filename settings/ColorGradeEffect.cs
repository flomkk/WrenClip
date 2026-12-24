// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace WrenClip.Settings;

/// <summary>
/// Live preview of the color as a pixel shader (ColorGrade.hlsl → ColorGrade.ps). An approximation of the computation in the core;
/// only the still frame on pause and the export are exact.
/// </summary>
public sealed class ColorGradeEffect : ShaderEffect
{
    private static readonly PixelShader Shader = new() { UriSource = new Uri($"pack://application:,,,/{typeof(ColorGradeEffect).Assembly.GetName().Name};component/ColorGrade.ps", UriKind.Absolute) };

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(ColorGradeEffect), 0);
    public static readonly DependencyProperty P0Property = Register(nameof(P0), 0, new Point4D(1, 1, 0, 1));
    public static readonly DependencyProperty P1Property = Register(nameof(P1), 1, new Point4D(0, 0, 0, 0));
    public static readonly DependencyProperty P2Property = Register(nameof(P2), 2, new Point4D(0, 0, 0, 0));

    private static DependencyProperty Register(string name, int register, Point4D value) =>
        DependencyProperty.Register(name, typeof(Point4D), typeof(ColorGradeEffect), new UIPropertyMetadata(value, PixelShaderConstantCallback(register)));

    public ColorGradeEffect()
    {
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(P0Property);
        UpdateShaderValue(P1Property);
        UpdateShaderValue(P2Property);
    }

    public Brush Input { get => (Brush)GetValue(InputProperty); set => SetValue(InputProperty, value); }
    public Point4D P0 { get => (Point4D)GetValue(P0Property); set => SetValue(P0Property, value); }
    public Point4D P1 { get => (Point4D)GetValue(P1Property); set => SetValue(P1Property, value); }
    public Point4D P2 { get => (Point4D)GetValue(P2Property); set => SetValue(P2Property, value); }

    /// <summary>Same conversion as ColorGrader in the core (temperature and tint act on the blue and red difference).</summary>
    public void Set(EditColor c)
    {
        double du = -c.Temperature / 100 * 12 + c.Tint / 100 * 10, dv = c.Temperature / 100 * 9 + c.Tint / 100 * 10;
        P0 = new Point4D(Math.Pow(2, c.Exposure / 2.2), 1 + c.Contrast / 100, c.Fade / 100 * 0.18, c.Saturation / 100);
        P1 = new Point4D(c.Shadows / 100, c.Highlights / 100, c.Blacks / 100, c.Whites / 100);
        P2 = new Point4D(du / 224, dv / 224, c.Vibrance / 100, c.Vignette / 100);
    }
}
