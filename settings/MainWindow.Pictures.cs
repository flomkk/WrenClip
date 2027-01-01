// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace WrenClip.Settings;

// Second picture track ("Bild 2"): the page in the library, the settings of the selected picture, and the layer that shows it over
// the video while playing. The export gets exactly what is drawn here (EditPicture.ToSpec).
public partial class MainWindow
{
    private PictureOverlay? _pictureOverlay;
    private List<string>? _myPictures;
    private readonly Dictionary<string, BitmapSource?> _videoThumbs = [];

    private List<string> MyPictures
    {
        get
        {
            if (_myPictures != null) return _myPictures;
            try { _myPictures = Db.Get("editorPictures") is { } text ? JsonSerializer.Deserialize<List<string>>(text) : null; }
            catch (Exception ex) when (ex is JsonException or DbException) { DebugLog.Write("WARN", "Editor pictures: " + DebugLog.Msg(ex)); }
            return _myPictures ??= [];
        }
    }

    // ------------------------------------------------------------------ library

    private void BuildPicturesPage()
    {
        string filter = "";
        var grid = new UniformGrid { Columns = TileColumns, Margin = new Thickness(2, 2, 4, 0), VerticalAlignment = VerticalAlignment.Top };
        var add = FxButton(L.T("Bild oder Video vom PC"), (_, _) => PickPictures(), L.T("Zum Beispiel dein Logo oder ein Video deiner Kamera. Es liegt über dem Clip und hat keinen Ton."));
        add.Margin = new Thickness(0, 8, 12, 8);
        void Show()
        {
            grid.Children.Clear();
            if (filter != "shapes")
                foreach (string file in MyPictures)
                {
                    var sample = new EditPicture { File = file, Form = "", Aspect = 16 / 9.0 };
                    var thumb = new PictureThumb(sample);
                    bool there = File.Exists(file);
                    if (there) ShowThumb(thumb, file);
                    var tile = Tile(Path.GetFileName(file), thumb, () => AddPicture(file));
                    (tile.ToolTip, tile.IsEnabled) = (there ? file : L.F("Nicht mehr da: {0}", file), there);
                    ToolTipService.SetShowOnDisabled(tile, true);
                    var forget = new MenuItem { Header = L.T("Aus der Liste entfernen") };
                    forget.Click += (_, _) => { MyPictures.Remove(file); SaveMyPictures(); Show(); };
                    tile.ContextMenu = new ContextMenu { Items = { forget } };
                    ContextMenuService.SetShowOnDisabled(tile, true);
                    grid.Children.Add(tile);
                }
            if (filter != "mine")
                foreach (var (id, name) in EditPicture.Shapes)
                    grid.Children.Add(Tile(name, new PictureThumb(NewShape(id)), () => AddShape(id)));
            add.Visibility = filter == "shapes" ? Visibility.Collapsed : Visibility.Visible;
        }
        ChipRow(PagePictures, [("", L.T("Alle")), ("mine", L.T("Deine Bilder")), ("shapes", L.T("Formen"))], id => { filter = id; Show(); });
        var content = new StackPanel();
        content.Children.Add(grid);
        content.Children.Add(add);
        PagePictures.Children.Add(Scrolling(content, LibraryPages, 46));
        Show();
        _picturesChanged = Show;
        _libraryRefresh["Pictures"] = () => { foreach (var tile in grid.Children.OfType<ToggleButton>()) tile.IsChecked = false; };
    }

    private Action? _picturesChanged;

    private async void ShowThumb(PictureThumb thumb, string file)
    {
        if (!EditPicture.IsVideoFile(file))
        {
            thumb.Show(PictureArt.Load(file));
            return;
        }
        if (!_videoThumbs.TryGetValue(file, out var picture)) _videoThumbs[file] = picture = await VideoThumb(file);
        thumb.Show(picture);
    }

    private static async Task<BitmapSource?> VideoThumb(string file)
    {
        string name = Path.Combine(Core.TempDir, $"thumb-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Core.TempDir);
            var spec = new JsonObject { ["mode"] = "encode", ["segments"] = new JsonArray(new JsonObject { ["start"] = 0, ["end"] = 1 }), ["tracks"] = new JsonArray(), ["crop"] = new JsonArray(0, 0, 1, 1) };
            await File.WriteAllTextAsync(name + ".json", spec.ToJsonString());
            var result = await RunCoreJsonAsync(["--edit-still", file, name + ".bmp", name + ".json", "0.5", "320"]);
            return result?["ok"]?.GetValue<bool>() == true ? LoadBitmap(name + ".bmp") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            DebugLog.Write("WARN", "Video picture: " + DebugLog.Msg(ex));
            return null;
        }
        finally
        {
            try { File.Delete(name + ".json"); File.Delete(name + ".bmp"); } catch (IOException) { }
        }
    }

    private void SaveMyPictures() => Db.Set("editorPictures", JsonSerializer.Serialize(MyPictures), durable: false);

    private void PickPictures()
    {
        static string Pattern(IEnumerable<string> endings) => string.Join(";", endings.Select(e => "*" + e));
        var dialog = new OpenFileDialog
        {
            Title = L.T("Bild oder Video wählen"), Multiselect = true,
            Filter = L.T("Bilder und Videos") + "|" + Pattern(EditPicture.PictureFiles.Concat(EditPicture.VideoFiles)),
        };
        if (dialog.ShowDialog(this) != true) return;
        foreach (string file in dialog.FileNames)
        {
            MyPictures.Remove(file);
            MyPictures.Insert(0, file);
        }
        if (MyPictures.Count > 60) MyPictures.RemoveRange(60, MyPictures.Count - 60);
        SaveMyPictures();
        _picturesChanged?.Invoke();
        if (dialog.FileNames.Length == 1) AddPicture(dialog.FileName);
    }

    private static EditPicture NewShape(string shape) => new()
    {
        Shape = shape, End = 3, W = shape is "frame" or "line" ? 0.24 : 0.14, Aspect = shape switch { "frame" => 16 / 9.0, "arrow" => 1.6, "line" => 8, _ => 1 }, Thickness = shape == "line" ? 0.5 : 0.1,
    };

    private void AddShape(string shape)
    {
        var picture = NewShape(shape);
        AddBar(picture, p => p.Pictures.Add(picture));
    }

    private async void AddPicture(string file)
    {
        var picture = new EditPicture { File = file, End = 5 };
        if (picture.IsVideo)
        {
            var facts = await RunCoreJsonAsync(["--waveform", file, "0"]);
            double width = facts?["width"]?.GetValue<int>() ?? 0, height = facts?["height"]?.GetValue<int>() ?? 0;
            if (width < 1 || height < 1)
            {
                Fail(L.F("„{0}“ lässt sich nicht öffnen.", Path.GetFileName(file)));
                return;
            }
            (picture.Aspect, picture.End, picture.X, picture.Y, picture.W) = (width / height, Math.Max(0.5, facts!["duration"]?.GetValue<double>() ?? 5), 0.84, 0.82, 0.26);  // usually a camera: small and in the corner
        }
        else
        {
            if (PictureArt.Load(file) is not { } image)
            {
                Fail(L.F("„{0}“ lässt sich nicht öffnen.", Path.GetFileName(file)));
                return;
            }
            picture.Aspect = (double)image.PixelWidth / image.PixelHeight;
            picture.W = Math.Min(0.3, 0.5 * picture.Aspect / CropArea.VideoAspect);  // a tall one not higher than half the picture
        }
        if (_edit != null && Editing) AddBar(picture, p => p.Pictures.Add(picture));
    }

    /// <summary>Tile of a picture or a shape.</summary>
    private sealed class PictureThumb(EditPicture sample) : FrameworkElement
    {
        private BitmapSource? _picture;

        public void Show(BitmapSource? picture)
        {
            _picture = picture;
            InvalidateVisual();
        }

        protected override Size MeasureOverride(Size room)
        {
            double width = double.IsInfinity(room.Width) ? 82 : room.Width;
            return new Size(width, Math.Round(width * 47 / 82));
        }

        protected override void OnRender(DrawingContext dc)
        {
            var all = new Rect(RenderSize);
            if (sample.Shape != "")
            {
                double high = sample.Shape == "line" ? 4 : 24, wide = Math.Min(all.Width - 20, high * sample.Aspect);
                PictureArt.Draw(dc, sample, new Rect((all.Width - wide) / 2, (all.Height - high) / 2, wide, high), null);
            }
            else if (_picture != null)  // whole picture, a logo must not be cut off
            {
                double aspect = (double)_picture.PixelWidth / _picture.PixelHeight, w = Math.Min(all.Width, all.Height * aspect), h = w / aspect;
                if (aspect is > 1.5 and < 2) (w, h) = (all.Width, all.Width / aspect);
                dc.PushClip(new RectangleGeometry(all));
                dc.DrawImage(_picture, new Rect((all.Width - w) / 2, (all.Height - h) / 2, w, h));
                dc.Pop();
            }
        }
    }

    // ------------------------------------------------------------------ settings

    private double PictureTime(EditPicture p) => Math.Clamp(Timeline.SeqPosition - p.Start, 0, p.End - p.Start);

    /// <summary>Changes a value of the place: with keyframes the one at the playhead, which is created if needed.</summary>
    private void PlacePicture(EditPicture p, Action<EditKey> set)
    {
        var now = p.PlaceAt(PictureTime(p));
        if (p.Keys.Count == 0)
        {
            set(now);
            (p.X, p.Y, p.W, p.Rotation, p.Opacity) = (now.PosX, now.PosY, now.Scale, now.Rotation, now.Opacity);
        }
        else set(PictureKey(p));
    }

    private EditKey PictureKey(EditPicture p)
    {
        double time = PictureTime(p);
        if (p.Keys.FirstOrDefault(k => Math.Abs(k.Time - time) < 0.02) is { } there) return there;
        var key = p.PlaceAt(time);
        key = new EditKey { Time = time, PosX = key.PosX, PosY = key.PosY, Scale = key.Scale, Rotation = key.Rotation, Opacity = key.Opacity };
        p.Keys.Add(key);
        p.Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        return key;
    }

    private Border PickBox((string Tag, string Text)[] items, string current, Action<string> set)
    {
        var panel = Segments(items, out var box);
        Choose(panel, current);
        foreach (var radio in Choices(panel)) radio.Checked += (_, _) => { if (!_edLoading) { EndTitleGrab(); BarEdit(() => set((string)radio.Tag), rebuild: true); EndTitleGrab(); } };
        return box;
    }

    private void BuildPicturePage(StackPanel page, EditPicture p)
    {
        bool before = _edLoading;
        _edLoading = true;
        var heading = Section(page, p.Name);
        if (p.File != "")
        {
            heading.ToolTip = p.File;
            if (!File.Exists(p.File)) page.Children.Add(new TextBlock { Style = Res("EdHint"), Text = L.T("Diese Datei ist nicht mehr da. Lösch das Bild oder leg die Datei wieder an ihren Platz.") });
            OptionRow(page, L.T("Form"), PickBox([("", L.T("Eckig")), ("round", L.T("Rund")), ("circle", L.T("Kreis"))], p.Form, p.SetForm));
            OptionRow(page, L.T("Rahmen"), PickBox([("0", L.T("Kein")), ("1", L.T("Dünn")), ("2", L.T("Dick"))], p.Frame.ToString(Inv), v => p.Frame = int.Parse(v, Inv)));
            if (p.Frame > 0) OptionRow(page, L.T("Farbe"), Swatches(() => p.Color, c => p.Color = c));
        }
        else
        {
            OptionRow(page, L.T("Farbe"), Swatches(() => p.Color, c => p.Color = c));
            page.Children.Add(Slide(L.T("Linie"), 2, p.Shape == "line" ? 100 : 30, p.Thickness * 100, v => $"{v:0} %", v => p.Thickness = v / 100));
        }

        Section(page, L.T("Position"), Muted(p.Keys.Count switch { 0 => "", 1 => L.T("1 Keyframe"), var n => L.F("{0} Keyframes", n) })).ToolTip = L.T("Zieh das Bild im Video an die richtige Stelle, an den Ecken wird es größer oder kleiner");
        var at = p.PlaceAt(PictureTime(p));
        page.Children.Add(Slide(L.T("Waagerecht"), 0, 100, at.PosX * 100, v => $"{v:0} %", v => PlacePicture(p, k => k.PosX = v / 100)));
        page.Children.Add(Slide(L.T("Senkrecht"), 0, 100, at.PosY * 100, v => $"{v:0} %", v => PlacePicture(p, k => k.PosY = v / 100)));
        page.Children.Add(Slide(L.T("Größe"), 2, 150, at.Scale * 100, v => $"{v:0} %", v => PlacePicture(p, k => k.Scale = v / 100)));
        if (p.Shape is "frame" or "circle" or "arrow") page.Children.Add(Slide(L.T("Höhe"), 2, 150, 100 * at.Scale * CropArea.VideoAspect / p.Aspect, v => $"{v:0} %", v => p.Aspect = Math.Clamp(p.PlaceAt(PictureTime(p)).Scale * CropArea.VideoAspect / (v / 100), 0.05, 20)));
        page.Children.Add(Slide(L.T("Drehung"), -180, 180, at.Rotation, v => Signed(v, "°"), v => PlacePicture(p, k => k.Rotation = Math.Round(v))));
        page.Children.Add(Slide(L.T("Deckkraft"), 0, 100, at.Opacity * 100, v => $"{v:0} %", v => PlacePicture(p, k => k.Opacity = v / 100)));
        var key = FxButton(L.T("Keyframe setzen"), (_, _) => { EndTitleGrab(); BarEdit(() => PictureKey(p), rebuild: true); EndTitleGrab(); }, L.T("Hält die Werte an der Abspielposition fest; dazwischen bewegt sich das Bild von einem zum nächsten."));
        var clear = FxButton(L.T("Löschen"), (_, _) =>
        {
            EndTitleGrab();
            BarEdit(() =>
            {
                var now = p.PlaceAt(PictureTime(p));
                (p.X, p.Y, p.W, p.Rotation, p.Opacity) = (now.PosX, now.PosY, now.Scale, now.Rotation, now.Opacity);
                p.Keys.Clear();
            }, rebuild: true);
            EndTitleGrab();
        }, L.T("Alle Keyframes löschen; die Werte an der Abspielposition bleiben."), remove: true);
        clear.IsEnabled = p.Keys.Count > 0;
        var both = new UniformGrid { Columns = 2, Margin = new Thickness(-4, 8, -4, 4) };
        key.Margin = clear.Margin = new Thickness(4, 0, 4, 0);
        both.Children.Add(key);
        both.Children.Add(clear);
        page.Children.Add(both);
        if (p.Keys.Count > 1) OptionRow(page, L.T("Verlauf"), PickBox([("even", L.T("Gleichmäßig")), ("soft", L.T("Weich"))], p.Smooth ? "soft" : "even", v => p.Smooth = v == "soft"));

        BarTimes(page, p);
        (string, double)[] fades = [(L.T("Aus"), 0), (L.T("0,5 s"), 0.5), ("1 s", 1)];
        OptionRow(page, L.T("Einblenden"), SegBox(fades, p.FadeIn, v => p.FadeIn = v));
        OptionRow(page, L.T("Ausblenden##Blende"), SegBox(fades, p.FadeOut, v => p.FadeOut = v));
        BarRemove(page, p, p.Shape != "" ? L.T("Form löschen") : L.T("Bild löschen"));
        _edLoading = before;
    }

    /// <summary>The frame in the video for the selected picture; its place refers to the crop, the frame to the whole picture.</summary>
    private void ShowPictureArea(EditPicture p)
    {
        var at = p.PlaceAt(PictureTime(p));
        double w = at.Scale * _edit!.CropW, h = at.Scale * _edit.CropW * CropArea.VideoAspect / p.ShownAspect;
        EffectArea.VideoAspect = CropArea.VideoAspect;
        EffectArea.Set(new Rect(_edit.CropX + at.PosX * _edit.CropW - w / 2, _edit.CropY + at.PosY * _edit.CropH - h / 2, w, h), true);
    }

    private void TakePictureArea(EditPicture p)
    {
        Rect r = EffectArea.Crop;
        double old = p.PlaceAt(PictureTime(p)).Scale * _edit!.CropW, high = old * CropArea.VideoAspect / p.ShownAspect;
        PlacePicture(p, k =>
        {
            (k.PosX, k.PosY) = ((r.X + r.Width / 2 - _edit.CropX) / _edit.CropW, (r.Y + r.Height / 2 - _edit.CropY) / _edit.CropH);
            double across = Math.Abs(r.Width - old) / Math.Max(old, 1e-6), down = Math.Abs(r.Height - high) / Math.Max(high, 1e-6);
            if (Math.Max(across, down) > 1e-6) k.Scale = Math.Clamp((across > down ? r.Width : r.Height * p.ShownAspect / CropArea.VideoAspect) / _edit.CropW, 0.02, 1.5);  // keeps its proportions
        });
    }

    // ------------------------------------------------------------------ preview over the video

    /// <summary>True while something on the track moves.</summary>
    private bool ShowPictures(double at)
    {
        if (_pictureOverlay == null) return false;
        if (_edit == null || !Editing || _edit.Pictures.Count == 0 || VideoContent.ActualHeight < 10)
        {
            _pictureOverlay.Clear();
            return false;
        }
        var all = PictureRect();
        return _pictureOverlay.Show(_edit.Pictures, at, new Rect(all.X + _edit.CropX * all.Width, all.Y + _edit.CropY * all.Height, _edit.CropW * all.Width, _edit.CropH * all.Height), _isPlaying);
    }

    /// <summary>For the export: files with the drawn pictures and their place. Throws if a file is missing.</summary>
    private static List<string> AttachPictures(EditProject project, JsonObject spec, double width)
    {
        var files = new List<string>();
        if (project.Pictures.Count == 0) return files;
        foreach (var p in project.Pictures)
            if (p.File != "" && !File.Exists(p.File)) throw new FileNotFoundException(L.F("„{0}“ ist nicht mehr da.", p.Name));
        var list = new JsonArray();
        foreach (var p in project.Pictures)
        {
            var one = p.ToSpec(project.TitleShift, Core.TempDir, files.Count, width);
            files.Add((string)one["image"]!);
            if (one["mask"] is { } mask) files.Add((string)mask!);
            list.Add(one);
        }
        spec["pictures"] = list;
        return files;
    }

    /// <summary>Draws the second track. Videos run along with the clip, without sound.</summary>
    private sealed class PictureOverlay : FrameworkElement
    {
        private readonly Dictionary<string, MediaPlayer> _videos = [];
        private List<(EditPicture Picture, MediaPlayer? Video)> _shown = [];
        private double _at;
        private Rect _area;

        public PictureOverlay()
        {
            IsHitTestVisible = false;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        }

        public void Clear()
        {
            if (_videos.Count > 0)
            {
                foreach (var video in _videos.Values) video.Close();
                _videos.Clear();
            }
            if (_shown.Count == 0) return;
            _shown = [];
            InvalidateVisual();
        }

        public bool Show(List<EditPicture> pictures, double at, Rect area, bool playing)
        {
            var wanted = new HashSet<string>();
            _shown = [];
            bool moving = false;
            foreach (var p in pictures)
            {
                bool now = p.At(at);
                MediaPlayer? video = null;
                if (p.IsVideo && at > p.Start - 2 && at < p.End + 1)  // opened a moment ahead, so that it is there in time
                {
                    string key = p.File;
                    for (int i = 2; !wanted.Add(key); i++) key = p.File + "|" + i.ToString(Inv);
                    video = Follow(key, p.File, at - p.Start, now && playing);
                }
                if (!now) continue;
                _shown.Add((p, video));
                moving |= p.Keys.Count > 1 || p.FadeAt(at) < 1 || p.FadeIn > 0 && at < p.Start + p.FadeIn || p.FadeOut > 0 && at > p.End - p.FadeOut - 0.3;
            }
            foreach (string key in _videos.Keys.Where(k => !wanted.Contains(k)).ToList())
            {
                _videos[key].Close();
                _videos.Remove(key);
            }
            (_at, _area) = (at, area);
            InvalidateVisual();
            return moving;
        }

        private readonly HashSet<MediaPlayer> _running = [];

        /// <summary>The video at this second. While playing it runs by itself and is only put right when it is off.</summary>
        private MediaPlayer Follow(string key, string file, double time, bool run)
        {
            if (!_videos.TryGetValue(key, out var video))
            {
                _videos[key] = video = new MediaPlayer { ScrubbingEnabled = true, Volume = 0 };
                video.MediaFailed += (_, e) => DebugLog.Write("WARN", "Second track, video: " + (e.ErrorException is { } ex ? DebugLog.Msg(ex) : "cannot be played"));
                video.Open(new Uri(file));
                video.Pause();
            }
            var target = TimeSpan.FromSeconds(Math.Max(0, time));
            if (video.NaturalDuration.HasTimeSpan && target > video.NaturalDuration.TimeSpan) target = video.NaturalDuration.TimeSpan;
            double off = Math.Abs((video.Position - target).TotalSeconds);
            if (run)
            {
                if (_running.Add(video))
                {
                    video.Position = target;
                    video.Play();
                }
                else if (off > 0.25) video.Position = target;
            }
            else
            {
                if (_running.Remove(video)) video.Pause();
                if (off > 0.01) video.Position = target;
            }
            return video;
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_shown.Count == 0) return;
            dc.PushClip(new RectangleGeometry(_area));
            foreach (var (p, video) in _shown)
            {
                var place = p.PlaceAt(_at - p.Start);
                double w = place.Scale * _area.Width, h = w / p.ShownAspect, x = _area.X + place.PosX * _area.Width, y = _area.Y + place.PosY * _area.Height;
                dc.PushOpacity(Math.Clamp(place.Opacity * p.FadeAt(_at), 0, 1));
                dc.PushTransform(new RotateTransform(place.Rotation, x, y));
                PictureArt.Draw(dc, p, new Rect(x - w / 2, y - h / 2, w, h), p.File == "" || p.IsVideo ? null : PictureArt.Load(p.File), video);
                dc.Pop();
                dc.Pop();
            }
            dc.Pop();
        }
    }
}
