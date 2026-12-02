using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GrabEditor.Controls;
using GrabEditor.Models;
using GrabEditor.Services;

namespace GrabEditor;

// The preview engine. A master clock moves the playhead. Every clip that is "on" at that moment gets its own
// player; the players are laid over each other (position, size, turn, opacity) the same way the export does it.
public partial class MainWindow
{
    class LayerPlayer
    {
        public ClipItem Clip;
        public Track Track;
        public MediaItem Media;
        public MediaElement Video;          // videos and sounds
        public Image Picture;               // pictures
        public bool Ready;
        public bool Playing;
        public double PendingSeek;
        public ScaleTransform Scale;
        public RotateTransform Rot;
        public TranslateTransform Move;

        public FrameworkElement View => Video != null ? (FrameworkElement)Video : Picture;
    }

    readonly DispatcherTimer _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
    readonly List<LayerPlayer> _layers = new List<LayerPlayer>();
    readonly Stopwatch _clock = new Stopwatch();
    readonly Dictionary<string, BitmapImage> _images = new Dictionary<string, BitmapImage>();
    double _clockBase;
    bool _playing;

    readonly List<(TextItem Item, Border View)> _textViews = new List<(TextItem, Border)>();

    // ------------------------------------------------------------------ the playhead

    void SetTime(double t, bool seekPlayers)
    {
        t = Math.Max(0, Math.Min(_project.Duration, t));
        _time = t;
        Timeline.Time = t;
        UpdateTimeText();
        UpdateTextOverlayVisibility();
        if (seekPlayers) SyncLayers(t, true);
    }

    void UpdateTimeText()
    {
        TimeText.Text = Fmt.TimeTenths(_time) + " / " + Fmt.TimeTenths(_project.Duration);
    }

    void ScrollToTime()
    {
        var x = Timeline.XOf(_time);
        var left = TimelineScroll.HorizontalOffset + TimelineView.HeaderW;
        var right = TimelineScroll.HorizontalOffset + TimelineScroll.ViewportWidth;
        if (x > right - 60 || x < left + 10)
        {
            var target = x - TimelineView.HeaderW - (TimelineScroll.ViewportWidth - TimelineView.HeaderW) * 0.3;
            TimelineScroll.ScrollToHorizontalOffset(Math.Max(0, target));
        }
    }

    void Step(double seconds)
    {
        if (_project.ClipCount == 0) return;
        Pause();
        SetTime(_time + seconds, true);
        ScrollToTime();
    }

    void GoStart_Click(object sender, RoutedEventArgs e)
    {
        Pause();
        SetTime(0, true);
        ScrollToTime();
    }

    void GoEnd_Click(object sender, RoutedEventArgs e)
    {
        Pause();
        SetTime(_project.Duration, true);
        ScrollToTime();
    }

    // ------------------------------------------------------------------ play / pause and the clock

    void Play_Click(object sender, RoutedEventArgs e) => TogglePlay();

    void TogglePlay()
    {
        if (_playing) Pause(); else Play();
    }

    void Play()
    {
        if (_project.ClipCount == 0) return;
        if (_time >= _project.Duration - 0.05) SetTime(0, false);
        _playing = true;
        _clockBase = _time;
        _clock.Restart();
        UpdatePlayButton();
        SyncLayers(_time, true);
    }

    void Pause()
    {
        _playing = false;
        _clock.Stop();
        foreach (var lp in _layers)
        {
            if (lp.Video != null && lp.Playing)
            {
                try { lp.Video.Pause(); } catch { }
            }
            lp.Playing = false;
        }
        UpdatePlayButton();
    }

    void UpdatePlayButton()
    {
        BtnPlay.Content = _playing ? "\uE769" : "\uE768";
    }

    void Tick(object sender, EventArgs e)
    {
        if (!_playing) return;
        var t = _clockBase + _clock.Elapsed.TotalSeconds;
        if (t >= _project.Duration)
        {
            Pause();
            SetTime(_project.Duration, false);
            SyncLayers(_time, true);
            return;
        }
        SetTime(t, false);
        SyncLayers(t, false);
        ScrollToTime();
    }

    // ------------------------------------------------------------------ the layers

    static double FadeFactor(ClipItem c, double t)
    {
        var f = 1.0;
        var local = t - c.Start;
        if (c.FadeIn > 0.01 && local < c.FadeIn) f = Math.Max(0, local / c.FadeIn);
        var left = c.End - t;
        if (c.FadeOut > 0.01 && left < c.FadeOut) f = Math.Min(f, Math.Max(0, left / c.FadeOut));
        return f;
    }

    BitmapImage LoadPicture(string path)
    {
        if (_images.TryGetValue(path, out var cached)) return cached;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 1920;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            _images[path] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    LayerPlayer CreateLayer(Track track, ClipItem clip)
    {
        var media = _project.MediaOf(clip);
        if (media == null) return null;
        var lp = new LayerPlayer { Clip = clip, Track = track, Media = media };

        if (media.IsImage)
        {
            if (!File.Exists(media.Path)) return null;
            lp.Picture = new Image { Source = LoadPicture(media.Path), Stretch = Stretch.Uniform };
        }
        else
        {
            var path = MediaService.PreviewPath(media);
            if (path == "")
            {
                PreviewNote.Text = File.Exists(media.Path) ? "Getting the preview ready…" : "A file is missing:\n" + media.Name;
                return null;
            }
            var me = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Manual,
                ScrubbingEnabled = true,
                Stretch = Stretch.Uniform,
                IsMuted = true,
                Volume = 0,
            };
            me.MediaOpened += (s, e) => OnLayerOpened(lp);
            me.MediaFailed += (s, e) => OnLayerFailed(lp);
            lp.Video = me;
            lp.PendingSeek = clip.In;
        }

        var view = lp.View;
        lp.Scale = new ScaleTransform(1, 1);
        lp.Rot = new RotateTransform(0);
        lp.Move = new TranslateTransform();
        var group = new TransformGroup();
        group.Children.Add(lp.Scale);
        group.Children.Add(lp.Rot);
        group.Children.Add(lp.Move);
        view.RenderTransform = group;
        view.RenderTransformOrigin = new Point(0.5, 0.5);
        view.IsHitTestVisible = false;
        view.Opacity = 0;
        LayerHost.Children.Add(view);

        if (lp.Video != null)
        {
            lp.Video.Source = new Uri(MediaService.PreviewPath(media));
            lp.Video.Play();                    // starting is what makes it open; it is paused again when opened
        }
        else
        {
            lp.Ready = true;
        }
        return lp;
    }

    void OnLayerOpened(LayerPlayer lp)
    {
        if (!_layers.Contains(lp) || lp.Video == null) return;
        lp.Video.Pause();
        lp.Video.Position = TimeSpan.FromSeconds(lp.PendingSeek);
        lp.Ready = true;
        lp.Playing = false;
        SyncLayers(_time, false);
    }

    void OnLayerFailed(LayerPlayer lp)
    {
        var media = lp.Media;
        Release(lp);
        // Windows can't play this one directly: make a compatible copy
        if (media != null && File.Exists(media.Path) && !File.Exists(MediaService.ProxyPath(media)))
        {
            media.NeedsProxy = true;
            PreviewNote.Text = "Getting the preview ready…";
            _ = PrepareMediaAsync(media);
        }
        else
        {
            PreviewNote.Text = "A clip can't be previewed. It will still export.";
        }
    }

    void Release(LayerPlayer lp)
    {
        try
        {
            if (lp.Video != null)
            {
                lp.Video.Stop();
                lp.Video.Close();
                lp.Video.Source = null;
            }
        }
        catch
        {
            // already gone
        }
        LayerHost.Children.Remove(lp.View);
        _layers.Remove(lp);
    }

    void ReleaseAllLayers()
    {
        foreach (var lp in _layers.ToList()) Release(lp);
    }

    /// <summary>
    /// Makes the players match the playhead: the right clips on, the others off, each at the right spot.
    /// With seek true everything jumps to the exact position, otherwise it only corrects drift.
    /// </summary>
    void SyncLayers(double t, bool seek)
    {
        if (!_ready) return;
        var wanted = new List<(Track Track, ClipItem Clip, bool Active)>();
        foreach (var tr in _project.Tracks)
        {
            if (tr.Kind == "text") continue;
            foreach (var c in tr.Clips)
            {
                var active = t >= c.Start && t < c.End;
                var soon = _playing && !active && c.Start > t && c.Start - t <= 1.5;
                if (active || soon) wanted.Add((tr, c, active));
            }
        }

        foreach (var lp in _layers.ToList())
            if (!wanted.Any(w => ReferenceEquals(w.Clip, lp.Clip))) Release(lp);

        var anyActive = false;
        foreach (var w in wanted)
        {
            var lp = _layers.FirstOrDefault(x => ReferenceEquals(x.Clip, w.Clip));
            if (lp == null)
            {
                lp = CreateLayer(w.Track, w.Clip);
                if (lp == null) continue;
                _layers.Add(lp);
            }
            lp.Track = w.Track;
            UpdateLayer(lp, t, w.Active, seek);
            Panel.SetZIndex(lp.View, _project.Tracks.Count - _project.Tracks.IndexOf(w.Track));
            if (w.Active && lp.Ready) anyActive = true;
        }
        if (anyActive || wanted.Count == 0) PreviewNote.Text = "";
        UpdateSelectionOverlay();
    }

    void UpdateLayer(LayerPlayer lp, double t, bool active, bool seek)
    {
        var c = lp.Clip;
        var tr = lp.Track;
        var mediaPos = active ? c.In + Math.Max(0, t - c.Start) * c.Speed : c.In;
        mediaPos = Math.Min(mediaPos, c.Out);
        var fade = FadeFactor(c, t);

        if (lp.Video != null)
        {
            var me = lp.Video;
            me.SpeedRatio = c.Speed;
            me.Volume = Math.Min(1.0, c.Volume * fade);
            me.IsMuted = tr.Muted || !active;

            if (!lp.Ready)
            {
                lp.PendingSeek = mediaPos;
            }
            else
            {
                var shouldPlay = _playing && active;
                if (seek) me.Position = TimeSpan.FromSeconds(mediaPos);
                if (shouldPlay)
                {
                    if (!lp.Playing)
                    {
                        if (!seek) me.Position = TimeSpan.FromSeconds(mediaPos);
                        me.Play();
                        lp.Playing = true;
                    }
                    else if (!seek && Math.Abs(me.Position.TotalSeconds - mediaPos) > 0.4)
                    {
                        me.Position = TimeSpan.FromSeconds(mediaPos);          // it drifted: bring it back
                    }
                }
                else if (lp.Playing)
                {
                    me.Pause();
                    lp.Playing = false;
                }
            }
        }
        ApplyVisual(lp, active, fade);
    }

    void ApplyVisual(LayerPlayer lp, bool active, double fade)
    {
        var c = lp.Clip;
        var fw = PreviewFrame.ActualWidth;
        var fh = PreviewFrame.ActualHeight;
        var shows = active && lp.Track.Kind == "video" && !lp.Track.Hidden && !lp.Media.IsAudioFile;
        lp.View.Opacity = shows ? c.Opacity * fade : 0;

        var stretch = c.Fill ? Stretch.UniformToFill : Stretch.Uniform;
        if (lp.Video != null) lp.Video.Stretch = stretch;
        if (lp.Picture != null) lp.Picture.Stretch = stretch;

        lp.Scale.ScaleX = c.Scale * (c.FlipH ? -1 : 1);
        lp.Scale.ScaleY = c.Scale;
        lp.Rot.Angle = c.Rotation;
        lp.Move.X = c.X * fw;
        lp.Move.Y = c.Y * fh;
    }

    // ------------------------------------------------------------------ preview frame and text

    void AspectHost_SizeChanged(object sender, SizeChangedEventArgs e) => FitPreviewFrame();

    void FitPreviewFrame()
    {
        if (AspectHost == null) return;
        var w = AspectHost.ActualWidth - 24;
        var h = AspectHost.ActualHeight - 24;
        if (w < 20 || h < 20) return;
        var ratio = _project.AspectRatio;
        double fw, fh;
        if (w / h > ratio) { fh = h; fw = fh * ratio; }
        else { fw = w; fh = fw / ratio; }
        PreviewFrame.Width = fw;
        PreviewFrame.Height = fh;
        PreviewFrame.UpdateLayout();
        RebuildTextOverlays();
        SyncLayers(_time, false);
    }

    void RebuildTextOverlays()
    {
        TextLayer.Children.Clear();
        _textViews.Clear();
        var frameHeight = PreviewFrame.Height;
        if (double.IsNaN(frameHeight) || frameHeight <= 0) return;

        foreach (var t in _project.AllTexts)
        {
            Brush color;
            try { color = (Brush)new BrushConverter().ConvertFromString(t.Color); }
            catch { color = Brushes.White; }

            var block = new TextBlock
            {
                Text = t.Text,
                Foreground = color,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = FontWeights.SemiBold,
                FontSize = Math.Max(6, frameHeight * t.Size / 100.0),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            if (!t.Box)
            {
                block.Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = Colors.Black, BlurRadius = 6, ShadowDepth = 1, Opacity = 0.9,
                };
            }

            var view = new Border
            {
                Child = block,
                Background = t.Box ? new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)) : Brushes.Transparent,
                Padding = t.Box ? new Thickness(14, 6, 14, 6) : new Thickness(0),
                CornerRadius = new CornerRadius(6),
                HorizontalAlignment = HorizontalAlignment.Center,
                MaxWidth = PreviewFrame.Width * 0.92,
                Margin = new Thickness(0, frameHeight * 0.08, 0, frameHeight * 0.08),
                VerticalAlignment = t.Position == "top" ? VerticalAlignment.Top
                    : t.Position == "center" ? VerticalAlignment.Center : VerticalAlignment.Bottom,
            };
            TextLayer.Children.Add(view);
            _textViews.Add((t, view));
        }
        UpdateTextOverlayVisibility();
    }

    void UpdateTextOverlayVisibility()
    {
        foreach (var (item, view) in _textViews)
            view.Visibility = _time >= item.Start && _time < item.End ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ moving layers in the preview

    enum CanvasMode { None, Move, Scale }

    CanvasMode _cMode;
    Point _cStart;
    Point _cCenter;
    double _cStartX, _cStartY, _cStartScale, _cStartDist;
    bool _cUndone;

    static double Distance(Point a, Point b)
    {
        return Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    }

    /// <summary>How big the picture of a clip is in the frame (fit or fill, then the size setting).</summary>
    static (double W, double H) DisplaySize(MediaItem m, ClipItem c, double fw, double fh)
    {
        var ar = m != null && m.Width > 0 && m.Height > 0 ? (double)m.Width / m.Height : fw / fh;
        double w, h;
        if (c.Fill)
        {
            if (ar > fw / fh) { h = fh; w = h * ar; } else { w = fw; h = w / ar; }
        }
        else
        {
            if (ar > fw / fh) { w = fw; h = w / ar; } else { h = fh; w = h * ar; }
        }
        return (w * c.Scale, h * c.Scale);
    }

    bool HitClipPoint(ClipItem c, Point p, double fw, double fh)
    {
        var size = DisplaySize(_project.MediaOf(c), c, fw, fh);
        var cx = fw / 2 + c.X * fw;
        var cy = fh / 2 + c.Y * fh;
        var a = c.Rotation * Math.PI / 180;
        var dx = p.X - cx;
        var dy = p.Y - cy;
        var lx = dx * Math.Cos(a) + dy * Math.Sin(a);
        var ly = -dx * Math.Sin(a) + dy * Math.Cos(a);
        return Math.Abs(lx) <= size.W / 2 && Math.Abs(ly) <= size.H / 2;
    }

    ClipItem HitTopClip(Point p)
    {
        var fw = PreviewFrame.ActualWidth;
        var fh = PreviewFrame.ActualHeight;
        if (fw < 5 || fh < 5) return null;
        foreach (var tr in _project.Tracks)           // the first track is the one on top
        {
            if (tr.Kind != "video" || tr.Hidden) continue;
            foreach (var c in tr.Clips)
                if (_time >= c.Start && _time < c.End && HitClipPoint(c, p, fw, fh)) return c;
        }
        return null;
    }

    /// <summary>The outline and the corner dot around the selected layer.</summary>
    void UpdateSelectionOverlay()
    {
        var c = _selClip;
        var tr = c != null ? _project.TrackOf(c) : null;
        var media = c != null ? _project.MediaOf(c) : null;
        var fw = PreviewFrame.ActualWidth;
        var fh = PreviewFrame.ActualHeight;
        var show = c != null && tr != null && tr.Kind == "video" && !tr.Hidden && media != null
                   && _time >= c.Start && _time < c.End && fw > 5 && fh > 5;
        if (!show)
        {
            SelBox.Visibility = Visibility.Collapsed;
            SelHandle.Visibility = Visibility.Collapsed;
            return;
        }

        var size = DisplaySize(media, c, fw, fh);
        var cx = fw / 2 + c.X * fw;
        var cy = fh / 2 + c.Y * fh;
        SelBox.Width = Math.Max(4, size.W);
        SelBox.Height = Math.Max(4, size.H);
        Canvas.SetLeft(SelBox, cx - size.W / 2);
        Canvas.SetTop(SelBox, cy - size.H / 2);
        SelBox.RenderTransform = new RotateTransform(c.Rotation);
        SelBox.Visibility = Visibility.Visible;

        var a = c.Rotation * Math.PI / 180;
        var ox = size.W / 2;
        var oy = size.H / 2;
        var hx = cx + ox * Math.Cos(a) - oy * Math.Sin(a);
        var hy = cy + ox * Math.Sin(a) + oy * Math.Cos(a);
        Canvas.SetLeft(SelHandle, hx - 7);
        Canvas.SetTop(SelHandle, hy - 7);
        SelHandle.Visibility = Visibility.Visible;
    }

    void Canvas_Down(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(SelectionCanvas);
        var fw = PreviewFrame.ActualWidth;
        var fh = PreviewFrame.ActualHeight;
        _cMode = CanvasMode.None;
        _cUndone = false;
        e.Handled = true;
        if (fw < 5 || fh < 5) return;

        // the corner dot: change the size
        if (_selClip != null && SelHandle.Visibility == Visibility.Visible)
        {
            var hp = new Point(Canvas.GetLeft(SelHandle) + 7, Canvas.GetTop(SelHandle) + 7);
            if (Distance(p, hp) <= 14 && !(_project.TrackOf(_selClip)?.Locked ?? false))
            {
                _cCenter = new Point(fw / 2 + _selClip.X * fw, fh / 2 + _selClip.Y * fh);
                _cStartDist = Math.Max(5, Distance(p, _cCenter));
                _cStartScale = _selClip.Scale;
                _cMode = CanvasMode.Scale;
                SelectionCanvas.CaptureMouse();
                return;
            }
        }

        var hit = HitTopClip(p);
        if (hit == null)
        {
            Timeline.Select(null, null);
            return;
        }
        if (!ReferenceEquals(hit, _selClip)) Timeline.Select(hit, null);
        if (_project.TrackOf(hit)?.Locked ?? false) return;
        _cStart = p;
        _cStartX = hit.X;
        _cStartY = hit.Y;
        _cMode = CanvasMode.Move;
        SelectionCanvas.CaptureMouse();
    }

    void Canvas_Move(object sender, MouseEventArgs e)
    {
        if (_cMode == CanvasMode.None || _selClip == null || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(SelectionCanvas);
        var fw = PreviewFrame.ActualWidth;
        var fh = PreviewFrame.ActualHeight;
        var c = _selClip;

        if (_cMode == CanvasMode.Move)
        {
            if (!_cUndone)
            {
                if (Distance(p, _cStart) < 3) return;
                PushUndo();
                _cUndone = true;
            }
            c.X = Math.Max(-2, Math.Min(2, _cStartX + (p.X - _cStart.X) / fw));
            c.Y = Math.Max(-2, Math.Min(2, _cStartY + (p.Y - _cStart.Y) / fh));
            if (Math.Abs(c.X) < 0.012) c.X = 0;          // stick to the centre lines
            if (Math.Abs(c.Y) < 0.012) c.Y = 0;
        }
        else
        {
            if (!_cUndone) { PushUndo(); _cUndone = true; }
            var scale = _cStartScale * Distance(p, _cCenter) / _cStartDist;
            if (Math.Abs(scale - 1.0) < 0.03) scale = 1.0;
            c.Scale = Math.Max(0.1, Math.Min(8, scale));
        }
        MarkDirty();
        SyncLayers(_time, false);
        UpdateInspector();
    }

    void Canvas_Up(object sender, MouseButtonEventArgs e)
    {
        _cMode = CanvasMode.None;
        SelectionCanvas.ReleaseMouseCapture();
    }
}
