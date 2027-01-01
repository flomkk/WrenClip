// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;

namespace WrenClip.Settings;

// Effects on the picture: the page in the library, the settings of the selected effect and its place in the picture.
// An effect is a bar above the video like a text (EditEffect); the core computes it, MainWindow.LiveFx.cs shows it while playing.
public partial class MainWindow
{
    private void InitEffects()
    {
        EffectArea.EditStarting += () => { PausePlayback(); EndTitleGrab(); };
        EffectArea.Editing += () => BarEdit(TakeEffectArea);
        EffectArea.Edited += () => { EndTitleGrab(); BuildTitlePage(); RefreshEffectArea(); };
    }

    private void BuildEffectsPage() =>
        Catalogue(PageEffects, "effect", [.. EditEffect.Kinds.Select(k => new EditOffer(k.Id, k.Name, k.Group))], [("motion", L.T("Bewegung")), ("hide", L.T("Verdecken")), ("style", L.T("Stil"))],
            o => new EditThumb { EffectKind = o.Id },
            o => Timeline.SelectedBar is EditEffect e && e.Kind == o.Id, _ => _edit!.OutputLength > 0.1,
            o =>
            {
                var effect = EditEffect.New(o.Id);
                AddBar(effect, p => p.Effects.Add(effect));
            });

    private void BuildEffectPage(StackPanel page, EditEffect e)
    {
        bool before = _edLoading;
        _edLoading = true;
        Section(page, EditEffect.NameOf(e.Kind));
        if (e.HasStrength) page.Children.Add(Slide(L.T("Stärke"), 5, 100, e.Strength * 100, v => $"{v:0} %", v => e.Strength = v / 100));
        else page.Children.Add(new TextBlock { Style = Res("EdHint"), Text = L.T("Die linke Hälfte des Bildes erscheint rechts gespiegelt.") });

        if (e.HasArea || e.HasPoint)
        {
            Section(page, e.HasArea ? L.T("Bereich") : L.T("Position")).ToolTip = L.T("Zieh den Rahmen im Bild an die richtige Stelle");
            page.Children.Add(Slide(L.T("Waagerecht"), 0, 100, e.X * 100, v => $"{v:0} %", v => e.X = v / 100));
            page.Children.Add(Slide(L.T("Senkrecht"), 0, 100, e.Y * 100, v => $"{v:0} %", v => e.Y = v / 100));
            if (e.HasArea)
            {
                page.Children.Add(Slide(L.T("Breite"), 2, 100, e.W * 100, v => $"{v:0} %", v => e.W = v / 100));
                page.Children.Add(Slide(L.T("Höhe"), 2, 100, e.H * 100, v => $"{v:0} %", v => e.H = v / 100));
            }
            if (e.HasCircle) page.Children.Add(Slide(L.T("Größe"), 10, 100, e.H * 100, v => $"{v:0} %", v => e.H = v / 100));
        }
        BarTimes(page, e);
        BarRemove(page, e, L.T("Effekt löschen"));
        _edLoading = before;
    }

    /// <summary>Frame over the picture where the selected effect works.</summary>
    private void RefreshEffectArea()
    {
        if (EffectArea.IsMouseCaptured) return;
        if (_edit != null && Editing && Timeline.SelectedBar is EditPicture picture)
        {
            ShowPictureArea(picture);
            return;
        }
        if (_edit == null || !Editing || Timeline.SelectedBar is not EditEffect e || !e.HasArea && !e.HasPoint)
        {
            EffectArea.Set(new Rect(0, 0, 0, 0), false);
            return;
        }
        EffectArea.VideoAspect = CropArea.VideoAspect;
        double h = e.HasArea || e.HasCircle ? e.H : 0.08, w = e.HasArea ? e.W : h / CropArea.VideoAspect;
        EffectArea.Set(new Rect(e.X - w / 2, e.Y - h / 2, w, h), e.HasArea || e.HasCircle);
    }

    private void TakeEffectArea()
    {
        if (Timeline.SelectedBar is EditPicture picture) TakePictureArea(picture);
        if (Timeline.SelectedBar is not EditEffect e) return;
        Rect r = EffectArea.Crop;
        (e.X, e.Y) = (r.X + r.Width / 2, r.Y + r.Height / 2);
        if (e.HasArea) (e.W, e.H) = (r.Width, r.Height);
        else if (e.HasCircle) e.H = Math.Clamp(Math.Abs(r.Height - e.H) > 1e-6 ? r.Height : r.Width * CropArea.VideoAspect, 0.1, 1);
    }
}
