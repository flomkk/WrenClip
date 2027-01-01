// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace WrenClip.Settings;

/// <summary>
/// Live preview of the effects and transitions as pixel shaders (Shaders/PictureFx.hlsl). Same formulas as src/output/PictureFx.cpp;
/// only the still frame on pause and the export are exact.
/// </summary>
public sealed class PictureFxEffect : ShaderEffect
{
    private static readonly Dictionary<string, PixelShader> Shaders = [];
    private static readonly string[] Cuts = ["dissolve", "push", "wipe", "zoom", "spin", "glitch", "circle", "flash", "stripes"];  // numbers in the shader

    /// <summary>The graphics card can do it; otherwise only the still frame shows the effects.</summary>
    public static bool Supported => RenderCapability.IsPixelShaderVersionSupported(3, 0);

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(PictureFxEffect), 0);
    public static readonly DependencyProperty BeforeProperty = RegisterPixelShaderSamplerProperty(nameof(Before), typeof(PictureFxEffect), 1);
    public static readonly DependencyProperty AProperty = Register<Point4D>(nameof(A), 0);
    public static readonly DependencyProperty BProperty = Register<Point4D>(nameof(B), 1);
    public static readonly DependencyProperty CropProperty = Register<Point4D>(nameof(Crop), 2);
    public static readonly DependencyProperty AspectProperty = Register<double>(nameof(Aspect), 3);

    private static DependencyProperty Register<T>(string name, int register) where T : struct =>
        DependencyProperty.Register(name, typeof(T), typeof(PictureFxEffect), new UIPropertyMetadata(default(T), PixelShaderConstantCallback(register)));

    public PictureFxEffect()
    {
        foreach (var property in new[] { InputProperty, BeforeProperty, AProperty, BProperty, CropProperty, AspectProperty }) UpdateShaderValue(property);
    }

    public Brush Input { get => (Brush)GetValue(InputProperty); set => SetValue(InputProperty, value); }
    public Brush? Before { get => (Brush?)GetValue(BeforeProperty); set => SetValue(BeforeProperty, value); }
    public Point4D A { get => (Point4D)GetValue(AProperty); set => SetValue(AProperty, value); }
    public Point4D B { get => (Point4D)GetValue(BProperty); set => SetValue(BProperty, value); }
    public Point4D Crop { get => (Point4D)GetValue(CropProperty); set => SetValue(CropProperty, value); }
    public double Aspect { get => (double)GetValue(AspectProperty); set => SetValue(AspectProperty, value); }

    private void Use(string shader, Point4D a, Point4D b = default)
    {
        if (!Shaders.TryGetValue(shader, out var code))
        {
            code = new PixelShader { UriSource = new Uri($"pack://application:,,,/{typeof(PictureFxEffect).Assembly.GetName().Name};component/Shaders/{shader}.ps", UriKind.Absolute) };
            code.Freeze();
            Shaders[shader] = code;
        }
        if (!ReferenceEquals(PixelShader, code)) PixelShader = code;
        (A, B) = (a, b);
    }

    /// <summary>The part of the picture that counts and its shape.</summary>
    public void Frame(Rect crop, double videoAspect)
    {
        Crop = new Point4D(crop.X, crop.Y, crop.Width, crop.Height);
        Aspect = videoAspect * crop.Width / Math.Max(0.01, crop.Height);
    }

    private static double Ease(double p)
    {
        p = Math.Clamp(p, 0, 1);
        return p * p * (3 - 2 * p);
    }

    /// <summary>u = seconds since the start of the effect.</summary>
    public void Set(EditEffect fx, double u)
    {
        double length = Math.Max(0.01, fx.End - fx.Start), power = Math.Clamp(fx.Strength, 0, 1);
        double Hold(double ramp) => Ease(Math.Min(u, length - u) / Math.Min(ramp, length / 2));
        double x = (fx.X - Crop.X) / Crop.Z, y = (fx.Y - Crop.Y) / Crop.W, w = fx.W / Crop.Z, h = fx.H / Crop.W;
        var area = new Point4D(x - w / 2, y - h / 2, x + w / 2, y + h / 2);
        var point = new Point4D(x, y, h / 2, 0);
        switch (fx.Kind)
        {
            case "zoomIn": Use("Move", new Point4D(1 / (1 + Hold(0.45) * power * 1.6), x, y, 0)); break;
            case "pan": Use("Move", new Point4D(1 / (1 + power * 0.5), Math.Clamp(u / length, 0, 1), y, 0)); break;
            case "pulse": Use("Move", new Point4D(1 / (1 + power * 0.25 * Math.Exp(-7 * (u % 0.5))), x, y, 0)); break;
            case "mirror": Use("Move", new Point4D(1, 0.5, 0.5, 1)); break;
            case "shake":
                double k = power * 0.05 * Hold(0.15), scale = 1 + 2 * k;
                Use("Move", new Point4D(1 / scale, 0.5, 0.5, 0), new Point4D(k * (Math.Sin(u * 41) * 0.6 + Math.Sin(u * 67 + 1) * 0.4) / scale, k * (Math.Sin(u * 53 + 2) * 0.6 + Math.Sin(u * 31 + 4) * 0.4) / scale, 0, 0));
                break;
            case "flash":
                double white = 1 - Math.Clamp(u / length, 0, 1);
                Use("Tone", new Point4D(power * white * white, 0, 0, 0));
                break;
            case "vignette": Use("Tone", new Point4D(0, power * Hold(0.3), 0, 0)); break;
            case "spot": Use("Tone", new Point4D(0, 0, power * Hold(0.3), 0), point); break;
            case "bars": Use("Tone", new Point4D(0, 0, 0, power * 0.25 * Hold(0.45))); break;
            case "glitch":
                double beat = Math.Floor(u * 12), burst = beat * 0.618 % 1 < 0.55 ? 1 : 0.15;
                Use("Glitch", new Point4D(power * burst, beat, 0.014 * power * burst, 0));
                break;
            case "shift": Use("Shift", new Point4D(power * 0.02, 0, 0, 0)); break;
            case "pixelate": Use("Pixelate", new Point4D(0.015 + 0.06 * power, 0, 0, 0), area); break;
            case "blur": Use("BlurArea", new Point4D(0.02 + 0.11 * power, 0, 0, 0), area); break;
            case "depth": Use("Depth", new Point4D(0.05 * power * Hold(0.3), 0, 0, 0), point); break;
            case "vhs": Use("Vhs", new Point4D(power, Math.Floor(u * 24) % 97, u * 0.35 % 1.3, 1080)); break;
            case "grain": Use("Grain", new Point4D(power, Math.Floor(u * 24) % 97, 720, 0)); break;
        }
    }

    /// <summary>p = progress of the transition, 0 … 1.</summary>
    public void Set(string transition, double p)
    {
        double e = Ease(p), swing = Math.Sin(Math.PI * Math.Clamp(p, 0, 1));
        if (transition == "whip") Use("CutBlur", new Point4D(1, e, swing * 0.12, 0));
        else if (transition == "blur") Use("CutBlur", new Point4D(0, e, swing * 0.11, 0));
        else Use("Cut", new Point4D(Math.Max(0, Array.IndexOf(Cuts, transition)), e, p, swing), new Point4D(Math.Floor(p * 10), 0, 0, 0));
    }
}
