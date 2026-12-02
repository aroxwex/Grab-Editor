using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GrabEditor.Models;
using GrabEditor.Services;

namespace GrabEditor.Controls;

/// <summary>
/// The multi-track timeline. Rows are tracks (text on top, then video layers, then sound).
/// The ruler and the track headers stay in view while you scroll.
/// Drag a clip to move it (also to another track), drag its edges to trim it, click the ruler to move the playhead.
/// Edges snap to each other and to the playhead (hold Alt to turn snapping off for one drag).
/// </summary>
public class TimelineView : FrameworkElement
{
    public const double HeaderW = 124;
    const double RulerH = 30;
    const double TopGap = 8;
    const double RowGap = 6;
    const double Pad = 12;
    const double Edge = 7;
    const double SnapPx = 8;
    const double MinLength = 0.1;

    static Brush Make(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
        b.Freeze();
        return b;
    }

    static Pen MakePen(string hex, double w)
    {
        var p = new Pen(Make(hex), w);
        p.Freeze();
        return p;
    }

    static readonly Brush BgBrush = Make("#151515");
    static readonly Brush LaneBrush = Make("#1A1A1A");
    static readonly Brush ClipBrush = Make("#2B2B2B");
    static readonly Brush AudioBrush = Make("#222A27");
    static readonly Brush TextBlockBrush = Make("#3A3A3A");
    static readonly Brush TextBlockSelBrush = Make("#505050");
    static readonly Brush TextBrush = Make("#EDEDED");
    static readonly Brush MutedBrush = Make("#8A8A8A");
    static readonly Brush DimBrush = Make("#5A5A5A");
    static readonly Brush WhiteBrush = Make("#FFFFFF");
    static readonly Brush ShadeBrush = Make("#99000000");
    static readonly Brush FogBrush = Make("#AA151515");
    static readonly Brush HeaderBrush = Make("#202020");
    static readonly Brush RulerBrush = Make("#151515");
    static readonly Brush DropBrush = Make("#22FFFFFF");
    static readonly Pen MajorPen = MakePen("#5A5A5A", 1);
    static readonly Pen MinorPen = MakePen("#363636", 1);
    static readonly Pen SelectPen = MakePen("#FFFFFF", 2);
    static readonly Pen PlayheadPen = MakePen("#FFFFFF", 2);
    static readonly Pen SnapPen = MakePen("#AAFFFFFF", 1);
    static readonly Pen DropPen = MakePen("#FFFFFF", 2);
    static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

    enum Mode { None, Scrub, Move, TrimLeft, TrimRight, TextResize }

    Project _p;
    double _pps = 80;
    double _time;
    ClipItem _selClip;
    TextItem _selText;
    ScrollViewer _sv;
    double[] _tops = new double[0];
    double _contentH = 120;

    Mode _mode;
    Point _down;
    bool _moved;
    bool _editStarted;
    ClipItem _dragClip;
    TextItem _dragText;
    Track _dragTrack;
    double _origStart, _origIn, _origOut, _origEnd, _origDur;
    int _ghostRow;
    double _ghostStart;
    double _snapTime = -1;

    int _dropRow = -1;
    double _dropTime;
    bool _dropActive;

    /// <summary>Gives the picture to draw inside a clip (by media id). May return null.</summary>
    public Func<string, ImageSource> ThumbProvider;
    /// <summary>Gives the picture of the sound wave of a media file (by media id). May return null.</summary>
    public Func<string, ImageSource> WaveProvider;
    public bool Magnet = true;

    public event Action<double> TimeRequested;
    public event Action SelectionChanged;
    public event Action EditStarting;
    public event Action Edited;
    public event Action EditFinished;
    public event Action<string, int, double> MediaDropped;     // media id, track row (-1: none fits), time
    public event Action<int, string> TrackAction;               // row, "hide" | "mute" | "lock"

    public TimelineView()
    {
        Focusable = false;
        AllowDrop = true;
        SnapsToDevicePixels = true;
        Loaded += (s, e) => HookScroll();
    }

    void HookScroll()
    {
        DependencyObject d = this;
        while (d != null && !(d is ScrollViewer)) d = VisualTreeHelper.GetParent(d);
        var sv = d as ScrollViewer;
        if (sv == null || ReferenceEquals(sv, _sv)) return;
        if (_sv != null) _sv.ScrollChanged -= OnScroll;
        _sv = sv;
        _sv.ScrollChanged += OnScroll;
    }

    void OnScroll(object sender, ScrollChangedEventArgs e) => InvalidateVisual();

    // ------------------------------------------------------------------ state

    public Project Project
    {
        get => _p;
        set
        {
            _p = value;
            _selClip = null;
            _selText = null;
            Refresh();
        }
    }

    public double Pps
    {
        get => _pps;
        set
        {
            _pps = Math.Max(6, Math.Min(600, value));
            Refresh();
        }
    }

    public double Time
    {
        get => _time;
        set
        {
            _time = Math.Max(0, value);
            InvalidateVisual();
        }
    }

    public ClipItem SelectedClip => _selClip;
    public TextItem SelectedText => _selText;

    public void Select(ClipItem clip, TextItem text)
    {
        _selClip = clip;
        _selText = text;
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    public void Refresh()
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>Content x of a time, so the window can scroll the playhead into view.</summary>
    public double XOf(double seconds) => X(seconds);

    double X(double t) => HeaderW + Pad + t * _pps;
    double T(double x) => (x - HeaderW - Pad) / _pps;

    void ComputeRows()
    {
        var n = _p != null ? _p.Tracks.Count : 0;
        if (_tops.Length != n) _tops = new double[n];
        var y = RulerH + TopGap;
        for (var i = 0; i < n; i++)
        {
            _tops[i] = y;
            y += _p.Tracks[i].Height + RowGap;
        }
        _contentH = y + 12;
    }

    int RowAt(double y)
    {
        if (_p == null) return -1;
        for (var i = 0; i < _p.Tracks.Count && i < _tops.Length; i++)
            if (y >= _tops[i] - RowGap / 2 && y <= _tops[i] + _p.Tracks[i].Height + RowGap / 2) return i;
        return -1;
    }

    Rect ClipRect(int row, ClipItem c) => new Rect(X(c.Start), _tops[row] + 2, Math.Max(3, c.Length * _pps), _p.Tracks[row].Height - 4);
    Rect TextRect(int row, TextItem t) => new Rect(X(t.Start), _tops[row] + 2, Math.Max(12, t.Duration * _pps), _p.Tracks[row].Height - 4);

    protected override Size MeasureOverride(Size availableSize)
    {
        ComputeRows();
        var duration = _p != null ? _p.Duration : 0;
        return new Size(HeaderW + Pad * 2 + (Math.Max(duration, 10) + 30) * _pps, Math.Max(_contentH, 90));
    }

    FormattedText Txt(string s, double size, Brush brush, double maxWidth, bool bold = false, FontFamily family = null)
    {
        var ft = new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(family ?? new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
            size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        ft.MaxTextWidth = Math.Max(1, maxWidth);
        ft.MaxLineCount = 1;
        ft.Trimming = TextTrimming.CharacterEllipsis;
        return ft;
    }

    // ------------------------------------------------------------------ drawing

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        ComputeRows();

        var vx = _sv != null ? _sv.HorizontalOffset : 0;
        var vy = _sv != null ? _sv.VerticalOffset : 0;
        var vw = _sv != null && _sv.ViewportWidth > 0 ? _sv.ViewportWidth : w;

        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        if (_p == null) return;

        // lanes and what is on them
        for (var i = 0; i < _p.Tracks.Count; i++)
        {
            var tr = _p.Tracks[i];
            var lane = new Rect(HeaderW, _tops[i], Math.Max(0, w - HeaderW), tr.Height);
            dc.DrawRoundedRectangle(LaneBrush, null, lane, 6, 6);
            foreach (var c in tr.Clips) DrawClip(dc, tr, i, c);
            foreach (var t in tr.Texts) DrawText(dc, tr, i, t);
            if (tr.Hidden || tr.Locked)
                dc.DrawRoundedRectangle(FogBrush, null, lane, 6, 6);
        }

        if (_p.ClipCount == 0)
        {
            var main = _p.MainVideoRow();
            if (main >= 0)
                dc.DrawText(Txt("Drop clips here, or double-click one in the Media panel", 13, MutedBrush, vw - HeaderW - 40),
                    new Point(Math.Max(vx, 0) + HeaderW + 20, _tops[main] + _p.Tracks[main].Height / 2 - 9));
        }

        // dragging a clip: where it will land
        if (_mode == Mode.Move && _moved && _ghostRow >= 0 && _ghostRow < _p.Tracks.Count)
        {
            var tr = _p.Tracks[_ghostRow];
            var len = _dragClip != null ? _dragClip.Length : _dragText.Duration;
            var r = new Rect(X(_ghostStart), _tops[_ghostRow] + 2, Math.Max(6, len * _pps), tr.Height - 4);
            dc.PushOpacity(0.65);
            dc.DrawRoundedRectangle(_dragClip != null ? ClipBrush : TextBlockBrush, SelectPen, r, 6, 6);
            dc.Pop();
        }

        // dragging media from the library: where it would go
        if (_dropActive && _dropRow >= 0 && _dropRow < _p.Tracks.Count)
        {
            var lane = new Rect(HeaderW, _tops[_dropRow], Math.Max(0, w - HeaderW), _p.Tracks[_dropRow].Height);
            dc.DrawRoundedRectangle(DropBrush, DropPen, lane, 6, 6);
            var dx = X(_dropTime);
            dc.DrawLine(DropPen, new Point(dx, lane.Top - 2), new Point(dx, lane.Bottom + 2));
        }

        if (_snapTime >= 0)
        {
            var sx = X(_snapTime);
            dc.DrawLine(SnapPen, new Point(sx, vy + RulerH), new Point(sx, h));
        }

        // playhead line
        var px = X(_time);
        dc.DrawLine(PlayheadPen, new Point(px, vy + RulerH), new Point(px, h));

        DrawRuler(dc, vx, vy, vw);

        // playhead head, over the ruler
        var head = new StreamGeometry();
        using (var ctx = head.Open())
        {
            ctx.BeginFigure(new Point(px - 7, vy + 3), true, true);
            ctx.LineTo(new Point(px + 7, vy + 3), true, false);
            ctx.LineTo(new Point(px, vy + 16), true, false);
        }
        head.Freeze();
        dc.DrawGeometry(WhiteBrush, null, head);

        DrawHeaders(dc, vx, vy);
    }

    void DrawRuler(DrawingContext dc, double vx, double vy, double vw)
    {
        dc.DrawRectangle(RulerBrush, null, new Rect(vx, vy, vw, RulerH));
        double[] steps = { 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800 };
        var step = steps[steps.Length - 1];
        foreach (var s in steps)
        {
            if (s * _pps >= 80) { step = s; break; }
        }
        var minor = step / 5;
        var first = Math.Max(0, (int)Math.Floor(T(vx + HeaderW) / minor) - 1);
        var last = (int)Math.Ceiling(T(vx + vw) / minor) + 1;
        for (var k = first; k <= last; k++)
        {
            var t = k * minor;
            var x = X(t);
            if (x < vx + HeaderW) continue;
            var major = k % 5 == 0;
            dc.DrawLine(major ? MajorPen : MinorPen, new Point(x, vy + (major ? 16 : 23)), new Point(x, vy + RulerH - 3));
            if (major)
                dc.DrawText(Txt(step < 1 ? Fmt.TimeTenths(t) : Fmt.Time(t), 11, MutedBrush, 90), new Point(x + 4, vy + 1));
        }
    }

    // icons in the track header: id, glyph, state
    IEnumerable<(string Id, string Glyph, bool On)> HeaderIcons(Track tr)
    {
        if (tr.Kind == "video")
        {
            yield return ("hide", "\uE7B3", !tr.Hidden);
            yield return ("mute", tr.Muted ? "\uE74F" : "\uE767", !tr.Muted);
        }
        else if (tr.Kind == "audio")
        {
            yield return ("mute", tr.Muted ? "\uE74F" : "\uE767", !tr.Muted);
        }
        yield return ("lock", tr.Locked ? "\uE72E" : "\uE785", tr.Locked);
    }

    Rect IconRect(double vx, int row, int index)
    {
        var tr = _p.Tracks[row];
        var x = vx + HeaderW - 6 - (index + 1) * 26;
        return new Rect(x, _tops[row] + (tr.Height - 24) / 2, 24, 24);
    }

    void DrawHeaders(DrawingContext dc, double vx, double vy)
    {
        // opaque column behind the headers so clips slide under them
        dc.DrawRectangle(RulerBrush, null, new Rect(vx, vy, HeaderW, Math.Max(ActualHeight, 10)));
        for (var i = 0; i < _p.Tracks.Count; i++)
        {
            var tr = _p.Tracks[i];
            var box = new Rect(vx + 2, _tops[i], HeaderW - 6, tr.Height);
            dc.DrawRoundedRectangle(HeaderBrush, null, box, 6, 6);
            dc.DrawText(Txt(_p.Label(tr), 12.5, TextBrush, 36, true), new Point(vx + 12, _tops[i] + (tr.Height - 17) / 2));

            // icons are listed right to left
            var icons = HeaderIcons(tr).ToList();
            for (var k = 0; k < icons.Count; k++)
            {
                var r = IconRect(vx, i, icons.Count - 1 - k);
                var ft = Txt(icons[k].Glyph, 13, icons[k].On ? TextBrush : DimBrush, 24, false, IconFont);
                dc.DrawText(ft, new Point(r.Left + (24 - ft.WidthIncludingTrailingWhitespace) / 2, r.Top + 4));
            }
        }
        // the corner above the headers
        dc.DrawRectangle(RulerBrush, null, new Rect(vx, vy, HeaderW, RulerH));
    }

    void DrawClip(DrawingContext dc, Track tr, int row, ClipItem c)
    {
        var r = ClipRect(row, c);
        var media = _p.MediaOf(c);
        var selected = c == _selClip;
        var ghosted = _mode == Mode.Move && _moved && c == _dragClip;
        if (ghosted) dc.PushOpacity(0.35);

        var isAudio = tr.Kind == "audio";
        dc.DrawRoundedRectangle(isAudio ? AudioBrush : ClipBrush, null, r, 6, 6);

        dc.PushClip(new RectangleGeometry(r, 6, 6));
        if (isAudio)
        {
            var wave = media != null ? WaveProvider?.Invoke(c.MediaId) : null;
            if (wave != null && media.Duration > 0)
            {
                var brush = new ImageBrush(wave)
                {
                    Stretch = Stretch.Fill,
                    ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
                    Viewbox = new Rect(Math.Max(0, c.In / media.Duration), 0, Math.Max(0.001, (c.Out - c.In) / media.Duration), 1),
                };
                dc.DrawRectangle(brush, null, new Rect(r.Left, r.Top + 4, r.Width, r.Height - 8));
            }
        }
        else
        {
            var thumb = ThumbProvider?.Invoke(c.MediaId);
            if (thumb != null && thumb.Width > 0 && thumb.Height > 0)
            {
                var tileW = Math.Max(20, r.Height * (thumb.Width / thumb.Height));
                for (var x = r.Left; x < r.Right; x += tileW)
                    dc.DrawImage(thumb, new Rect(x, r.Top, tileW, r.Height));
            }
        }
        dc.DrawRectangle(ShadeBrush, null, new Rect(r.Left, r.Bottom - 20, r.Width, 20));
        dc.Pop();

        if (r.Width > 36)
        {
            var label = media != null ? media.Name : "clip";
            if (Math.Abs(c.Speed - 1.0) > 0.001) label += "  ·  " + c.Speed.ToString("0.##", CultureInfo.InvariantCulture) + "×";
            dc.DrawText(Txt(label, 11.5, TextBrush, r.Width - 14, true), new Point(r.Left + 8, r.Bottom - 18));
        }

        if (selected)
        {
            dc.DrawRoundedRectangle(null, SelectPen, r, 6, 6);
            var hh = Math.Min(24, r.Height - 12);
            dc.DrawRoundedRectangle(WhiteBrush, null, new Rect(r.Left + 2, r.Top + (r.Height - hh) / 2, 4, hh), 2, 2);
            dc.DrawRoundedRectangle(WhiteBrush, null, new Rect(r.Right - 6, r.Top + (r.Height - hh) / 2, 4, hh), 2, 2);
        }
        if (ghosted) dc.Pop();
    }

    void DrawText(DrawingContext dc, Track tr, int row, TextItem t)
    {
        var r = TextRect(row, t);
        var selected = t == _selText;
        var ghosted = _mode == Mode.Move && _moved && t == _dragText;
        if (ghosted) dc.PushOpacity(0.35);
        dc.DrawRoundedRectangle(selected ? TextBlockSelBrush : TextBlockBrush, selected ? SelectPen : null, r, 6, 6);
        if (r.Width > 28)
        {
            var first = (t.Text ?? "").Replace("\r", "").Split('\n')[0];
            dc.DrawText(Txt("T  " + first, 11.5, TextBrush, r.Width - 16), new Point(r.Left + 8, r.Top + (r.Height - 15) / 2));
        }
        if (selected)
            dc.DrawRoundedRectangle(WhiteBrush, null, new Rect(r.Right - 6, r.Top + 6, 4, r.Height - 12), 2, 2);
        if (ghosted) dc.Pop();
    }

    // ------------------------------------------------------------------ hit tests and snapping

    ClipItem HitClip(int row, double x)
    {
        foreach (var c in _p.Tracks[row].Clips)
        {
            var r = ClipRect(row, c);
            if (x >= r.Left - 1 && x <= r.Right + 1) return c;
        }
        return null;
    }

    TextItem HitText(int row, double x)
    {
        var texts = _p.Tracks[row].Texts;
        for (var i = texts.Count - 1; i >= 0; i--)
        {
            var r = TextRect(row, texts[i]);
            if (x >= r.Left && x <= r.Right) return texts[i];
        }
        return null;
    }

    List<double> SnapTargets(object except)
    {
        var list = new List<double> { 0, _time };
        foreach (var tr in _p.Tracks)
        {
            foreach (var c in tr.Clips) { if (ReferenceEquals(c, except)) continue; list.Add(c.Start); list.Add(c.End); }
            foreach (var t in tr.Texts) { if (ReferenceEquals(t, except)) continue; list.Add(t.Start); list.Add(t.End); }
        }
        return list;
    }

    double Snap(double time, List<double> targets)
    {
        _snapTime = -1;
        if (!Magnet || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) return time;
        var best = time;
        var bestDist = SnapPx;
        foreach (var s in targets)
        {
            var d = Math.Abs(X(s) - X(time));
            if (d < bestDist) { bestDist = d; best = s; _snapTime = s; }
        }
        return best;
    }

    string HeaderIconAt(double vx, Point p, out int row)
    {
        row = RowAt(p.Y);
        if (row < 0) return null;
        var icons = HeaderIcons(_p.Tracks[row]).ToList();
        for (var k = 0; k < icons.Count; k++)
        {
            if (IconRect(vx, row, icons.Count - 1 - k).Contains(p)) return icons[k].Id;
        }
        return null;
    }

    // ------------------------------------------------------------------ mouse

    void ScrubTo(double x)
    {
        var t = Math.Max(0, Snap(T(x), SnapTargets(null)));
        _time = t;
        InvalidateVisual();
        TimeRequested?.Invoke(t);
    }

    void BeginEdit()
    {
        if (_editStarted) return;
        _editStarted = true;
        EditStarting?.Invoke();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_p == null) return;
        ComputeRows();
        var p = e.GetPosition(this);
        var vx = _sv != null ? _sv.HorizontalOffset : 0;
        var vy = _sv != null ? _sv.VerticalOffset : 0;
        _down = p;
        _moved = false;
        _editStarted = false;
        _snapTime = -1;
        _dragClip = null;
        _dragText = null;
        _dragTrack = null;
        _mode = Mode.None;

        // headers (the icons)
        if (p.X < vx + HeaderW && p.Y >= vy + RulerH)
        {
            var id = HeaderIconAt(vx, p, out var headerRow);
            if (id != null && headerRow >= 0) TrackAction?.Invoke(headerRow, id);
            e.Handled = true;
            return;
        }

        CaptureMouse();

        if (p.Y < vy + RulerH)
        {
            _mode = Mode.Scrub;
            ScrubTo(p.X);
            e.Handled = true;
            return;
        }

        var row = RowAt(p.Y);
        if (row < 0)
        {
            Select(null, null);
            _mode = Mode.Scrub;
            ScrubTo(p.X);
            e.Handled = true;
            return;
        }

        var tr = _p.Tracks[row];
        if (tr.Kind == "text")
        {
            var t = HitText(row, p.X);
            if (t != null)
            {
                Select(null, t);
                if (!tr.Locked)
                {
                    _dragText = t;
                    _dragTrack = tr;
                    _ghostRow = row;
                    _origStart = t.Start;
                    _origDur = t.Duration;
                    var r = TextRect(row, t);
                    _mode = p.X >= r.Right - Math.Min(Edge, r.Width / 3) ? Mode.TextResize : Mode.Move;
                }
            }
            else
            {
                Select(null, null);
                _mode = Mode.Scrub;
                ScrubTo(p.X);
            }
        }
        else
        {
            var c = HitClip(row, p.X);
            if (c != null)
            {
                Select(c, null);
                if (!tr.Locked)
                {
                    _dragClip = c;
                    _dragTrack = tr;
                    _ghostRow = row;
                    _origStart = c.Start;
                    _origIn = c.In;
                    _origOut = c.Out;
                    _origEnd = c.End;
                    var r = ClipRect(row, c);
                    var edge = Math.Min(Edge, r.Width / 3);
                    if (p.X <= r.Left + edge) _mode = Mode.TrimLeft;
                    else if (p.X >= r.Right - edge) _mode = Mode.TrimRight;
                    else _mode = Mode.Move;
                }
            }
            else
            {
                Select(null, null);
                _mode = Mode.Scrub;
                ScrubTo(p.X);
            }
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_p == null) return;
        var p = e.GetPosition(this);
        if (_mode == Mode.None || !IsMouseCaptured)
        {
            UpdateCursor(p);
            return;
        }

        var dx = p.X - _down.X;
        var dy = p.Y - _down.Y;
        switch (_mode)
        {
            case Mode.Scrub:
                ScrubTo(p.X);
                break;

            case Mode.Move:
                {
                    if (!_moved && Math.Abs(dx) < 4 && Math.Abs(dy) < 4) break;
                    _moved = true;
                    object item = _dragClip != null ? (object)_dragClip : _dragText;
                    var len = _dragClip != null ? _dragClip.Length : _dragText.Duration;
                    var desired = Math.Max(0, _origStart + dx / _pps);
                    var targets = SnapTargets(item);
                    var snapped = Snap(desired, targets);
                    if (_snapTime >= 0) desired = snapped;
                    else
                    {
                        var endSnapped = Snap(desired + len, targets);
                        if (_snapTime >= 0) desired = Math.Max(0, endSnapped - len);
                    }
                    var row = RowAt(p.Y);
                    if (row >= 0 && _p.Tracks[row].Kind == _dragTrack.Kind && !_p.Tracks[row].Locked) _ghostRow = row;
                    _ghostStart = _p.FreeStart(_p.Tracks[_ghostRow], item, desired, len);
                    InvalidateVisual();
                }
                break;

            case Mode.TrimLeft:
                {
                    if (Math.Abs(dx) < 2 && !_editStarted) break;
                    BeginEdit();
                    var c = _dragClip;
                    var media = _p.MediaOf(c);
                    var image = media != null && media.IsImage;
                    var desired = Snap(_origStart + dx / _pps, SnapTargets(c));
                    double prevEnd = 0;
                    foreach (var o in _dragTrack.Clips)
                        if (!ReferenceEquals(o, c) && o.End <= _origStart + 1e-6) prevEnd = Math.Max(prevEnd, o.End);
                    var minStart = Math.Max(prevEnd, image ? 0 : _origStart - _origIn / c.Speed);
                    var maxStart = _origEnd - MinLength;
                    var start = Math.Max(minStart, Math.Min(maxStart, desired));
                    c.Start = start;
                    if (image) c.Out = (_origEnd - start) * c.Speed;
                    else c.In = _origIn + (start - _origStart) * c.Speed;
                    Changed();
                }
                break;

            case Mode.TrimRight:
                {
                    if (Math.Abs(dx) < 2 && !_editStarted) break;
                    BeginEdit();
                    var c = _dragClip;
                    var media = _p.MediaOf(c);
                    var image = media != null && media.IsImage;
                    var desired = Snap(_origEnd + dx / _pps, SnapTargets(c));
                    var nextStart = double.MaxValue;
                    foreach (var o in _dragTrack.Clips)
                        if (!ReferenceEquals(o, c) && o.Start >= _origEnd - 1e-6) nextStart = Math.Min(nextStart, o.Start);
                    var maxEnd = nextStart;
                    if (!image && media != null) maxEnd = Math.Min(maxEnd, c.Start + (media.Duration - c.In) / c.Speed);
                    var end = Math.Max(c.Start + MinLength, Math.Min(maxEnd, desired));
                    c.Out = c.In + (end - c.Start) * c.Speed;
                    Changed();
                }
                break;

            case Mode.TextResize:
                {
                    if (Math.Abs(dx) < 2 && !_editStarted) break;
                    BeginEdit();
                    var t = _dragText;
                    var nextStart = double.MaxValue;
                    foreach (var o in _dragTrack.Texts)
                        if (!ReferenceEquals(o, t) && o.Start >= t.Start + _origDur - 1e-6) nextStart = Math.Min(nextStart, o.Start);
                    var end = Snap(t.Start + _origDur + dx / _pps, SnapTargets(t));
                    end = Math.Min(end, nextStart);
                    t.Duration = Math.Max(0.3, end - t.Start);
                    Changed();
                }
                break;
        }
    }

    void Changed()
    {
        _p.Layout();
        Edited?.Invoke();
        Refresh();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_mode == Mode.Move && _moved && _dragTrack != null && _p != null)
        {
            var target = _p.Tracks[_ghostRow];
            if (target != _dragTrack || Math.Abs(_ghostStart - _origStart) > 1e-6)
            {
                BeginEdit();
                if (_dragClip != null)
                {
                    _dragTrack.Clips.Remove(_dragClip);
                    _dragClip.Start = _ghostStart;
                    target.Clips.Add(_dragClip);
                }
                else if (_dragText != null)
                {
                    _dragTrack.Texts.Remove(_dragText);
                    _dragText.Start = _ghostStart;
                    target.Texts.Add(_dragText);
                }
                Changed();
            }
        }

        var finished = _editStarted;
        _mode = Mode.None;
        _moved = false;
        _editStarted = false;
        _snapTime = -1;
        _dragClip = null;
        _dragText = null;
        _dragTrack = null;
        ReleaseMouseCapture();
        InvalidateVisual();
        if (finished) EditFinished?.Invoke();
    }

    void UpdateCursor(Point p)
    {
        Cursor = Cursors.Arrow;
        if (_p == null) return;
        var vx = _sv != null ? _sv.HorizontalOffset : 0;
        if (p.X < vx + HeaderW) return;
        var row = RowAt(p.Y);
        if (row < 0) return;
        var tr = _p.Tracks[row];
        if (tr.Kind == "text")
        {
            var t = HitText(row, p.X);
            if (t == null) return;
            var r = TextRect(row, t);
            Cursor = p.X >= r.Right - Math.Min(Edge, r.Width / 3) ? Cursors.SizeWE : Cursors.Hand;
        }
        else
        {
            var c = HitClip(row, p.X);
            if (c == null) return;
            var r = ClipRect(row, c);
            var edge = Math.Min(Edge, r.Width / 3);
            Cursor = p.X <= r.Left + edge || p.X >= r.Right - edge ? Cursors.SizeWE : Cursors.Hand;
        }
    }

    // ------------------------------------------------------------------ dropping media from the library

    string CompatibleKind(string mediaKind)
    {
        return mediaKind == "audio" ? "audio" : "video";
    }

    int NearestRow(string trackKind, double y)
    {
        var best = -1;
        var bestDist = double.MaxValue;
        for (var i = 0; i < _p.Tracks.Count; i++)
        {
            if (_p.Tracks[i].Kind != trackKind || _p.Tracks[i].Locked) continue;
            var center = _tops[i] + _p.Tracks[i].Height / 2;
            var d = Math.Abs(center - y);
            if (d < bestDist) { bestDist = d; best = i; }
        }
        return best;
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        if (_p != null && e.Data.GetDataPresent("grab-media"))
        {
            ComputeRows();
            e.Effects = DragDropEffects.Copy;
            var p = e.GetPosition(this);
            var kind = e.Data.GetData("grab-media-kind") as string ?? "video";
            _dropRow = NearestRow(CompatibleKind(kind), p.Y);
            _dropTime = Math.Max(0, T(p.X));
            _dropActive = true;
            InvalidateVisual();
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    protected override void OnDragLeave(DragEventArgs e)
    {
        _dropActive = false;
        InvalidateVisual();
    }

    protected override void OnDrop(DragEventArgs e)
    {
        var row = _dropRow;
        var time = _dropTime;
        _dropActive = false;
        InvalidateVisual();
        if (e.Data.GetDataPresent("grab-media"))
        {
            var id = e.Data.GetData("grab-media") as string;
            if (!string.IsNullOrEmpty(id)) MediaDropped?.Invoke(id, row, time);
            e.Handled = true;
        }
    }
}
