using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using GrabEditor.Controls;
using GrabEditor.Models;
using GrabEditor.Services;

namespace GrabEditor;

// Editing: split, delete, text, tracks, the inspector on the right and the timeline view.
public partial class MainWindow
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ------------------------------------------------------------------ helpers

    static string FormatSpeed(double v) => v.ToString("0.##", Inv) + "×";
    static string FormatPercent(double v) => ((int)Math.Round(v * 100)).ToString(Inv) + "%";
    static string FormatSeconds(double v) => v.ToString("0.0", Inv) + " s";
    static string FormatDegrees(double v) => ((int)Math.Round(v)).ToString(Inv) + "°";

    static bool TryNumber(string text, out double value)
    {
        var s = (text ?? "").Replace(",", ".").Replace("×", "").Replace("x", "").Replace("%", "").Replace("°", "").Replace("s", "").Trim();
        return double.TryParse(s, NumberStyles.Float, Inv, out value);
    }

    /// <summary>Called after the structure of the timeline changed (split, delete, add, undo...).</summary>
    void AfterStructureEdit()
    {
        _project.Layout();
        if (_time > _project.Duration) _time = _project.Duration;
        Timeline.Time = _time;
        MarkDirty();
        RefreshAll();
        SyncLayers(_time, true);
    }

    /// <summary>Called after a value of the selected clip changed.</summary>
    void AfterClipEdit()
    {
        _project.Layout();
        Timeline.Refresh();
        UpdateInfoTexts();
        UpdateClipInfoLine();
        MarkDirty();
        if (_time > _project.Duration) { _time = _project.Duration; Timeline.Time = _time; }
        UpdateTimeText();
        SyncLayers(_time, false);
    }

    bool Inside(ClipItem c) => _time > c.Start + 0.05 && _time < c.End - 0.05;

    ClipItem FirstClipUnderPlayhead()
    {
        foreach (var tr in _project.Tracks)
        {
            if (tr.Kind == "text" || tr.Locked) continue;
            foreach (var c in tr.Clips) if (Inside(c)) return c;
        }
        return null;
    }

    /// <summary>Puts a clip on the first track of that kind where it fits, or on a new track.</summary>
    void PlaceClip(ClipItem clip, string kind, double start)
    {
        var length = clip.Length;
        foreach (var tr in _project.Tracks)
        {
            if (tr.Kind != kind || tr.Locked) continue;
            if (_project.IsFree(tr, clip, start, length))
            {
                clip.Start = start;
                tr.Clips.Add(clip);
                return;
            }
        }
        var created = new Track { Kind = kind };
        if (kind == "audio") _project.Tracks.Add(created);
        else
        {
            var top = _project.FirstRow("video");
            _project.Tracks.Insert(top < 0 ? 0 : top, created);
        }
        clip.Start = start;
        created.Clips.Add(clip);
    }

    // ------------------------------------------------------------------ split / delete / duplicate

    void Split_Click(object sender, RoutedEventArgs e) => SplitAtPlayhead();
    void Delete_Click(object sender, RoutedEventArgs e) => DeleteSelection(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    void DupClip_Click(object sender, RoutedEventArgs e) => DuplicateSelected();
    void AddText_Click(object sender, RoutedEventArgs e) => AddTextAtPlayhead();

    void SplitAtPlayhead()
    {
        if (_project.ClipCount == 0) return;

        // the selected clip if the playhead is on it, otherwise every clip under the playhead
        var targets = new List<ClipItem>();
        var selectedTrack = _selClip != null ? _project.TrackOf(_selClip) : null;
        if (selectedTrack != null && !selectedTrack.Locked && Inside(_selClip)) targets.Add(_selClip);
        if (targets.Count == 0)
        {
            foreach (var tr in _project.Tracks)
            {
                if (tr.Kind == "text" || tr.Locked) continue;
                foreach (var c in tr.Clips) if (Inside(c)) targets.Add(c);
            }
        }
        if (targets.Count == 0)
        {
            Toast("Move the playhead onto a clip to split it");
            return;
        }

        PushUndo();
        ClipItem last = null;
        foreach (var c in targets)
        {
            var tr = _project.TrackOf(c);
            var media = _project.MediaOf(c);
            var second = c.Copy();
            second.Start = _time;
            if (media != null && media.IsImage)
            {
                second.In = 0;
                second.Out = (c.End - _time) * c.Speed;
                c.Out = (_time - c.Start) * c.Speed;
            }
            else
            {
                var cut = c.In + (_time - c.Start) * c.Speed;
                second.In = cut;
                c.Out = cut;
            }
            second.FadeIn = 0;
            c.FadeOut = 0;
            tr.Clips.Add(second);
            last = second;
        }
        AfterStructureEdit();
        Timeline.Select(last, null);
        Toast(targets.Count == 1 ? "Split" : "Split " + targets.Count + " clips");
    }

    void DeleteSelection(bool closeGap)
    {
        if (_selText != null)
        {
            var tr = _project.TrackOf(_selText);
            if (tr != null && tr.Locked) { Toast("That track is locked"); return; }
            PushUndo();
            tr?.Texts.Remove(_selText);
            Timeline.Select(null, null);
            AfterStructureEdit();
            Toast("Text deleted");
        }
        else if (_selClip != null)
        {
            var tr = _project.TrackOf(_selClip);
            if (tr != null && tr.Locked) { Toast("That track is locked"); return; }
            PushUndo();
            var gone = _selClip;
            tr?.Clips.Remove(gone);
            if (closeGap && tr != null)
            {
                foreach (var other in tr.Clips)
                    if (other.Start >= gone.End - 1e-6) other.Start = Math.Max(0, other.Start - gone.Length);
            }
            Timeline.Select(null, null);
            AfterStructureEdit();
            Toast(closeGap ? "Deleted, gap closed" : "Clip deleted");
        }
        else
        {
            Toast("Click a clip or a text first");
        }
    }

    void DuplicateSelected()
    {
        if (_selClip == null)
        {
            Toast("Click a clip first");
            return;
        }
        var tr = _project.TrackOf(_selClip);
        if (tr == null || tr.Locked) return;
        PushUndo();
        var copy = _selClip.Copy();
        copy.Start = _project.FreeStart(tr, copy, _selClip.End, copy.Length);
        tr.Clips.Add(copy);
        AfterStructureEdit();
        Timeline.Select(copy, null);
        Toast("Duplicated");
    }

    void TrimToPlayhead(bool start)
    {
        var c = _selClip != null && Inside(_selClip) ? _selClip : FirstClipUnderPlayhead();
        if (c == null)
        {
            Toast("Move the playhead onto a clip first");
            return;
        }
        PushUndo();
        var media = _project.MediaOf(c);
        var image = media != null && media.IsImage;
        if (start)
        {
            var d = _time - c.Start;
            c.Start = _time;
            if (image) c.Out -= d * c.Speed; else c.In += d * c.Speed;
        }
        else
        {
            c.Out = c.In + (_time - c.Start) * c.Speed;
        }
        Timeline.Select(c, null);
        AfterStructureEdit();
    }

    void Detach_Click(object sender, RoutedEventArgs e)
    {
        var c = _selClip;
        if (c == null) return;
        var media = _project.MediaOf(c);
        var tr = _project.TrackOf(c);
        if (media == null || !media.HasAudio || tr == null || tr.Kind != "video")
        {
            Toast("This clip has no sound to detach");
            return;
        }
        PushUndo();
        var sound = c.Copy();
        sound.Fill = false; sound.Scale = 1; sound.X = 0; sound.Y = 0; sound.Rotation = 0; sound.Opacity = 1; sound.FlipH = false;
        c.Volume = 0;
        PlaceClip(sound, "audio", c.Start);
        _ = EnsureWaveAsync(media);
        AfterStructureEdit();
        Timeline.Select(sound, null);
        Toast("The sound is now its own clip");
    }

    void AddTextAtPlayhead()
    {
        if (_project.Duration <= 0)
        {
            Toast("Add a clip first, then put text on it");
            return;
        }
        PushUndo();
        var start = _time;
        if (_project.Duration - start < 0.6) start = Math.Max(0, _project.Duration - 3);
        var item = new TextItem
        {
            Start = start,
            Duration = Math.Max(0.5, Math.Min(3, _project.Duration - start)),
        };

        Track target = null;
        foreach (var tr in _project.Tracks)
        {
            if (tr.Kind != "text" || tr.Locked) continue;
            if (_project.IsFree(tr, item, item.Start, item.Duration)) { target = tr; break; }
        }
        if (target == null)
        {
            target = new Track { Kind = "text" };
            _project.Tracks.Insert(0, target);
        }
        target.Texts.Add(item);

        Timeline.Select(null, item);
        AfterStructureEdit();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            TextEdit.Focus();
            TextEdit.SelectAll();
        }), DispatcherPriority.Input);
    }

    // ------------------------------------------------------------------ tracks

    void AddTrack_Click(object sender, RoutedEventArgs e)
    {
        TrackPopup.IsOpen = !TrackPopup.IsOpen;
    }

    void AddVideoTrack_Click(object sender, RoutedEventArgs e) => AddTrack("video");
    void AddAudioTrack_Click(object sender, RoutedEventArgs e) => AddTrack("audio");
    void AddTextTrack_Click(object sender, RoutedEventArgs e) => AddTrack("text");

    void AddTrack(string kind)
    {
        TrackPopup.IsOpen = false;
        PushUndo();
        var track = new Track { Kind = kind };
        if (kind == "video")
        {
            var top = _project.FirstRow("video");
            _project.Tracks.Insert(top < 0 ? 0 : top, track);          // a new layer above the others
        }
        else if (kind == "text")
        {
            _project.Tracks.Insert(0, track);
        }
        else
        {
            _project.Tracks.Add(track);
        }
        AfterStructureEdit();
        Toast(kind == "video" ? "New video track on top" : kind == "audio" ? "New sound track" : "New text track");
    }

    void RemoveEmptyTracks_Click(object sender, RoutedEventArgs e)
    {
        TrackPopup.IsOpen = false;
        var removable = _project.Tracks.Where(t => t.IsEmpty && _project.Tracks.Count(x => x.Kind == t.Kind) > 1).ToList();
        // never remove the last track of a kind
        foreach (var t in removable.ToList())
            if (_project.Tracks.Count(x => x.Kind == t.Kind && !removable.Contains(x)) == 0) removable.Remove(t);
        if (removable.Count == 0)
        {
            Toast("There are no empty tracks to remove");
            return;
        }
        PushUndo();
        foreach (var t in removable) _project.Tracks.Remove(t);
        AfterStructureEdit();
        Toast("Removed " + removable.Count + (removable.Count == 1 ? " empty track" : " empty tracks"));
    }

    void OnTrackAction(int row, string action)
    {
        if (row < 0 || row >= _project.Tracks.Count) return;
        var tr = _project.Tracks[row];
        PushUndo();
        switch (action)
        {
            case "hide": tr.Hidden = !tr.Hidden; break;
            case "mute": tr.Muted = !tr.Muted; break;
            case "lock":
                tr.Locked = !tr.Locked;
                if (tr.Locked)
                {
                    if (_selClip != null && tr.Clips.Contains(_selClip)) Timeline.Select(null, null);
                    if (_selText != null && tr.Texts.Contains(_selText)) Timeline.Select(null, null);
                }
                break;
        }
        MarkDirty();
        Timeline.Refresh();
        SyncLayers(_time, true);
    }

    // ------------------------------------------------------------------ project settings

    void Aspect_Click(object sender, RoutedEventArgs e)
    {
        var aspect = (string)((RadioButton)sender).Tag;
        if (aspect == _project.Aspect) return;
        PushUndo();
        _project.Aspect = aspect;
        MarkDirty();
        FitPreviewFrame();
        UpdateInfoTexts();
        Toast("Frame shape " + aspect + ". Use Fill or the size setting on a clip to adapt it.");
    }

    // ------------------------------------------------------------------ the inspector

    void UpdateClipInfoLine()
    {
        if (_selClip == null) return;
        ClipInfo.Text = Fmt.TimeTenths(_selClip.Length) + " long   ·   starts at " + Fmt.TimeTenths(_selClip.Start);
    }

    void UpdateInspector()
    {
        if (!_ready) return;
        _sync = true;
        try
        {
            InspectorEmpty.Visibility = _selClip == null && _selText == null ? Visibility.Visible : Visibility.Collapsed;
            ClipPanel.Visibility = _selClip != null ? Visibility.Visible : Visibility.Collapsed;
            TextPanel.Visibility = _selText != null ? Visibility.Visible : Visibility.Collapsed;

            if (_selClip != null)
            {
                var c = _selClip;
                var media = _project.MediaOf(c);
                var track = _project.TrackOf(c);
                var image = media != null && media.IsImage;
                var onSound = track != null && track.Kind == "audio";

                ClipKindLabel.Text = onSound ? "SOUND" : image ? "PICTURE" : "VIDEO CLIP";
                ClipTitle.Text = media != null ? media.Name : "Clip";
                SpeedSection.Visibility = image ? Visibility.Collapsed : Visibility.Visible;
                VolumeSection.Visibility = image ? Visibility.Collapsed : Visibility.Visible;
                TransformSection.Visibility = onSound ? Visibility.Collapsed : Visibility.Visible;
                BtnDetach.Visibility = !onSound && media != null && media.HasAudio ? Visibility.Visible : Visibility.Collapsed;
                UpdateClipInfoLine();

                SpeedSlider.Value = c.Speed;
                SpeedBox.Text = FormatSpeed(c.Speed);
                VolSlider.Value = Math.Round(c.Volume * 100);
                VolBox.Text = FormatPercent(c.Volume);
                FadeInSlider.Value = c.FadeIn;
                FadeInBox.Text = FormatSeconds(c.FadeIn);
                FadeOutSlider.Value = c.FadeOut;
                FadeOutBox.Text = FormatSeconds(c.FadeOut);

                RbFit.IsChecked = !c.Fill;
                RbFill.IsChecked = c.Fill;
                ScaleSlider.Value = Math.Round(c.Scale * 100);
                ScaleBox.Text = FormatPercent(c.Scale);
                PosXSlider.Value = Math.Round(c.X * 100);
                PosXBox.Text = FormatPercent(c.X);
                PosYSlider.Value = Math.Round(c.Y * 100);
                PosYBox.Text = FormatPercent(c.Y);
                RotSlider.Value = Math.Round(c.Rotation);
                RotBox.Text = FormatDegrees(c.Rotation);
                OpacitySlider.Value = Math.Round(c.Opacity * 100);
                OpacityBox.Text = FormatPercent(c.Opacity);
                FlipSwitch.IsChecked = c.FlipH;
            }

            if (_selText != null)
            {
                if (TextEdit.Text != _selText.Text) TextEdit.Text = _selText.Text;
                TextSizeSlider.Value = _selText.Size;
                TextSizeBox.Text = _selText.Size.ToString("0.#", Inv);
                RbPosTop.IsChecked = _selText.Position == "top";
                RbPosMid.IsChecked = _selText.Position == "center";
                RbPosBottom.IsChecked = _selText.Position != "top" && _selText.Position != "center";
                foreach (var sw in new[] { Sw1, Sw2, Sw3, Sw4, Sw5, Sw6 })
                    sw.IsChecked = string.Equals((string)sw.Tag, _selText.Color, StringComparison.OrdinalIgnoreCase);
                BoxSwitch.IsChecked = _selText.Box;
                TextStartBox.Text = Fmt.TimeTenths(_selText.Start);
                TextDurBox.Text = FormatSeconds(_selText.Duration);
            }
        }
        finally
        {
            _sync = false;
        }
        UpdateSelectionOverlay();
    }

    // one undo step per gesture: the snapshot is taken when the mouse goes down on a slider / the box gets focus
    void Gesture_Start(object sender, MouseButtonEventArgs e) => PushUndo();
    void Gesture_Start2(object sender, KeyboardFocusChangedEventArgs e) => PushUndo();

    void NumberBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Keyboard.ClearFocus();
        e.Handled = true;
    }

    // ---- values of the selected clip

    void SetBoxText(TextBox box, string text)
    {
        _sync = true;
        box.Text = text;
        _sync = false;
    }

    void SpeedSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _selClip == null) return;
        _selClip.Speed = Math.Round(e.NewValue, 2);
        SetBoxText(SpeedBox, FormatSpeed(_selClip.Speed));
        AfterClipEdit();
    }

    void SpeedBox_Commit(object sender, RoutedEventArgs e)
    {
        if (_sync || _selClip == null) return;
        if (TryNumber(SpeedBox.Text, out var v))
        {
            PushUndo();
            _selClip.Speed = Math.Max(0.25, Math.Min(4, Math.Round(v, 2)));
            AfterClipEdit();
        }
        UpdateInspector();
    }

    void VolSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _selClip == null) return;
        _selClip.Volume = Math.Round(e.NewValue) / 100.0;
        SetBoxText(VolBox, FormatPercent(_selClip.Volume));
        AfterClipEdit();
    }

    void VolBox_Commit(object sender, RoutedEventArgs e)
    {
        if (_sync || _selClip == null) return;
        if (TryNumber(VolBox.Text, out var v))
        {
            PushUndo();
            _selClip.Volume = Math.Max(0, Math.Min(200, Math.Round(v))) / 100.0;
            AfterClipEdit();
        }
        UpdateInspector();
    }

    void FadeInSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _selClip == null) return;
        _selClip.FadeIn = Math.Min(Math.Round(e.NewValue, 1), Math.Max(0, _selClip.Length - _selClip.FadeOut));
        SetBoxText(FadeInBox, FormatSeconds(_selClip.FadeIn));
        AfterClipEdit();
    }

    void FadeInBox_Commit(object sender, RoutedEventArgs e)
    {
        if (_sync || _selClip == null) return;
        if (TryNumber(FadeInBox.Text, out var v))
        {
            PushUndo();
            _selClip.FadeIn = Math.Max(0, Math.Min(Math.Min(10, v), Math.Max(0, _selClip.Length - _selClip.FadeOut)));
            AfterClipEdit();
        }
        UpdateInspector();
    }

    void FadeOutSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _selClip == null) return;
        _selClip.FadeOut = Math.Min(Math.Round(e.NewValue, 1), Math.Max(0, _selClip.Length - _selClip.FadeIn));
        SetBoxText(FadeOutBox, FormatSeconds(_selClip.FadeOut));
        AfterClipEdit();
    }

    void FadeOutBox_Commit(object sender, RoutedEventArgs e)
    {
        if (_sync || _selClip == null) return;
        if (TryNumber(FadeOutBox.Text, out var v))
        {
            PushUndo();
            _selClip.FadeOut = Math.Max(0, Math.Min(Math.Min(10, v), Math.Max(0, _selClip.Length - _selClip.FadeIn)));
            AfterClipEdit();
        }
        UpdateInspector();
    }

    // ---- how the picture sits in the frame

    void Fit_Click(object sender, RoutedEventArgs e)
    {
        if (_sync || _selClip == null) return;
        PushUndo();
        _selClip.Fill = RbFill.IsChecked == true;
        AfterClipEdit();
    }

    void ScaleSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _selClip == null) return;
        _selClip.Scale = Math.Round(e.NewValue) / 100.0;
        SetBoxText(ScaleBox, FormatPercent(_selClip.Scale));
        AfterClipEdit();
    }

    void ScaleBox_Commit(object sender, RoutedEventArgs e)
    {
        if (_sync || _selClip == null) return;
        if (TryNumber(ScaleBox.Text, out var v))
        {
            PushUndo();
            _selClip.Scale = Math.Max(10, Math.Min(400, Math.Round(v))) / 100.0;
            AfterClipEdit();
        }
        UpdateInspector();
    }

    void PosXSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _selClip == null) return;
        _selClip.X = Math.Round(e.NewValue) / 100.0;
        SetBoxText(PosXBox, FormatPercent(_selClip.X));
        AfterClipEdit();
    }

    void PosXBox_Commit(object sender, RoutedEventArgs e)
    {
        if (_sync || _selClip == null) return;
        if (TryNumber(PosXBox.Text, out var v))
        {
            PushUndo();
            _selClip.X = Math.Max(-200, Math.Min(200, Math.Round(v))) / 100.0;
            AfterClipEdit();
        }
        UpdateInspector();
    }

    void PosYSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _selClip == null) return;
        _selClip.Y = Math.Round(e.NewValue) / 100.0;
        SetBoxText(PosYBox, FormatPercent(_selClip.Y));
        AfterClipEdit();
    }

    void PosYBox_Commit(object sender, RoutedEventArgs e)
    {
        if (_sync || _selClip == null) return;
        if (TryNumber(PosYBox.Text, out var v))
        {
            PushUndo();
            _selClip.Y = Math.Max(-200, Math.Min(200, Math.Round(v))) / 100.0;
            AfterClipEdit();
        }
        UpdateInspector();
    }

    void RotSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _selClip == null) return;
        _selClip.Rotation = Math.Round(e.NewValue);
        SetBoxText(RotBox, FormatDegrees(_selClip.Rotation));
        AfterClipEdit();
    }

    void RotBox_Commit(object sender, RoutedEventArgs e)
    {
        if (_sync || _selClip == null) return;
        if (TryNumber(RotBox.Text, out var v))
        {
            PushUndo();
            _selClip.Rotation = Math.Max(-360, Math.Min(360, Math.Round(v)));
            AfterClipEdit();
        }
        UpdateInspector();
    }

    void OpacitySlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _selClip == null) return;
        _selClip.Opacity = Math.Round(e.NewValue) / 100.0;
        SetBoxText(OpacityBox, FormatPercent(_selClip.Opacity));
        AfterClipEdit();
    }

    void OpacityBox_Commit(object sender, RoutedEventArgs e)
    {
        if (_sync || _selClip == null) return;
        if (TryNumber(OpacityBox.Text, out var v))
        {
            PushUndo();
            _selClip.Opacity = Math.Max(0, Math.Min(100, Math.Round(v))) / 100.0;
            AfterClipEdit();
        }
        UpdateInspector();
    }

    void Flip_Click(object sender, RoutedEventArgs e)
    {
        if (_sync || _selClip == null) return;
        PushUndo();
        _selClip.FlipH = FlipSwitch.IsChecked == true;
        AfterClipEdit();
    }

    void ResetTransform_Click(object sender, RoutedEventArgs e)
    {
        if (_selClip == null) return;
        PushUndo();
        _selClip.Scale = 1; _selClip.X = 0; _selClip.Y = 0; _selClip.Rotation = 0; _selClip.Opacity = 1; _selClip.FlipH = false;
        AfterClipEdit();
        UpdateInspector();
    }

    // ---- text values

    void TextEdit_Changed(object sender, TextChangedEventArgs e)
    {
        if (_sync || _selText == null) return;
        _selText.Text = TextEdit.Text;
        RebuildTextOverlays();
        Timeline.Refresh();
        MarkDirty();
    }

    void TextSize_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _selText == null) return;
        _selText.Size = Math.Round(e.NewValue * 2) / 2;
        SetBoxText(TextSizeBox, _selText.Size.ToString("0.#", Inv));
        RebuildTextOverlays();
        MarkDirty();
    }

    void TextSizeBox_Commit(object sender, RoutedEventArgs e)
    {
        if (_sync || _selText == null) return;
        if (TryNumber(TextSizeBox.Text, out var v))
        {
            PushUndo();
            _selText.Size = Math.Max(2, Math.Min(20, v));
            RebuildTextOverlays();
            MarkDirty();
        }
        UpdateInspector();
    }

    void TextPos_Click(object sender, RoutedEventArgs e)
    {
        if (_sync || _selText == null) return;
        PushUndo();
        _selText.Position = (string)((RadioButton)sender).Tag;
        RebuildTextOverlays();
        MarkDirty();
    }

    void TextColor_Click(object sender, RoutedEventArgs e)
    {
        if (_sync || _selText == null) return;
        PushUndo();
        _selText.Color = (string)((RadioButton)sender).Tag;
        RebuildTextOverlays();
        MarkDirty();
    }

    void BoxSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_sync || _selText == null) return;
        PushUndo();
        _selText.Box = BoxSwitch.IsChecked == true;
        RebuildTextOverlays();
        MarkDirty();
    }

    void TextTime_Commit(object sender, RoutedEventArgs e)
    {
        if (_sync || _selText == null) return;
        PushUndo();
        if (Fmt.TryParseTime(TextStartBox.Text.Replace(",", "."), out var start))
            _selText.Start = Math.Max(0, start);
        if (TryNumber(TextDurBox.Text, out var dur))
            _selText.Duration = Math.Max(0.3, dur);
        _project.Layout();
        RebuildTextOverlays();
        Timeline.Refresh();
        MarkDirty();
        UpdateInspector();
    }

    // ------------------------------------------------------------------ timeline view

    void Snap_Click(object sender, RoutedEventArgs e)
    {
        Timeline.Magnet = SnapSwitch.IsChecked == true;
        EditorSettings.Current.Snap = Timeline.Magnet;
        EditorSettings.Save();
        Toast(Timeline.Magnet ? "Snapping on" : "Snapping off");
    }

    void Zoom_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        var anchor = Timeline.XOf(_time) - TimelineScroll.HorizontalOffset;
        Timeline.Pps = Math.Exp(ZoomSlider.Value);
        Timeline.UpdateLayout();
        TimelineScroll.ScrollToHorizontalOffset(Math.Max(0, Timeline.XOf(_time) - anchor));
    }

    void ZoomBy(double factor)
    {
        ZoomSlider.Value = Math.Max(ZoomSlider.Minimum, Math.Min(ZoomSlider.Maximum, Math.Log(Timeline.Pps * factor)));
    }

    void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomBy(1.25);
    void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomBy(0.8);

    void ZoomFit_Click(object sender, RoutedEventArgs e)
    {
        var available = Math.Max(100, TimelineScroll.ViewportWidth - TimelineView.HeaderW - 40);
        var duration = Math.Max(1, _project.Duration);
        ZoomSlider.Value = Math.Max(ZoomSlider.Minimum, Math.Min(ZoomSlider.Maximum, Math.Log(Math.Max(6, available / duration))));
        TimelineScroll.ScrollToHorizontalOffset(0);
    }

    void TimelineScroll_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            ZoomBy(e.Delta > 0 ? 1.15 : 1 / 1.15);
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            TimelineScroll.ScrollToHorizontalOffset(TimelineScroll.HorizontalOffset - e.Delta);
        else
            TimelineScroll.ScrollToVerticalOffset(TimelineScroll.VerticalOffset - e.Delta);
        e.Handled = true;
    }
}
