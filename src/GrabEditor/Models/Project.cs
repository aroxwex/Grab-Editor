using System.Text.Json;
using System.Text.Json.Serialization;

namespace GrabEditor.Models;

/// <summary>A file in the project's library: a video, a picture or a sound.</summary>
public class MediaItem
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "video";      // video | audio | image
    public double Duration { get; set; }
    public bool HasAudio { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool NeedsProxy { get; set; }

    [JsonIgnore] public bool IsImage => Kind == "image";
    [JsonIgnore] public bool IsAudioFile => Kind == "audio";
}

/// <summary>A piece of a media file placed somewhere on a track.</summary>
public class ClipItem
{
    public string MediaId { get; set; } = "";
    public double Start { get; set; }              // where it begins on the timeline
    public double In { get; set; }                 // seconds into the source file
    public double Out { get; set; }
    public double Speed { get; set; } = 1.0;
    public double Volume { get; set; } = 1.0;      // 0 - 2
    public double FadeIn { get; set; }
    public double FadeOut { get; set; }

    // how the picture sits in the frame
    public bool Fill { get; set; }                 // false = fit (bars), true = fill (crop)
    public double Scale { get; set; } = 1.0;       // on top of fit / fill
    public double X { get; set; }                  // -1 .. 1, fraction of the frame width
    public double Y { get; set; }
    public double Rotation { get; set; }           // degrees
    public double Opacity { get; set; } = 1.0;
    public bool FlipH { get; set; }

    [JsonIgnore] public double Length => (Out - In) / (Speed > 0 ? Speed : 1.0);
    [JsonIgnore] public double End => Start + Length;

    public ClipItem Copy()
    {
        return (ClipItem)MemberwiseClone();
    }
}

/// <summary>A caption or title shown over the video.</summary>
public class TextItem
{
    public string Text { get; set; } = "Your text";
    public double Start { get; set; }
    public double Duration { get; set; } = 3;
    public double Size { get; set; } = 7;                  // percent of the video height
    public string Color { get; set; } = "#FFFFFF";
    public string Position { get; set; } = "bottom";      // top | center | bottom
    public bool Box { get; set; }

    [JsonIgnore] public double End => Start + Duration;

    public TextItem Copy()
    {
        return (TextItem)MemberwiseClone();
    }
}

/// <summary>One row of the timeline. The higher a video track sits in the list, the closer to the viewer it is.</summary>
public class Track
{
    public string Kind { get; set; } = "video";    // video | audio | text
    public bool Hidden { get; set; }               // video tracks: don't show the picture
    public bool Muted { get; set; }                // video and audio tracks: no sound
    public bool Locked { get; set; }
    public List<ClipItem> Clips { get; set; } = new List<ClipItem>();
    public List<TextItem> Texts { get; set; } = new List<TextItem>();

    [JsonIgnore] public double Height => Kind == "video" ? 60 : Kind == "audio" ? 48 : 38;
    [JsonIgnore] public bool IsEmpty => Clips.Count == 0 && Texts.Count == 0;
}

public class Project
{
    public string Name { get; set; } = "Untitled";
    public string Aspect { get; set; } = "16:9";          // 16:9 | 9:16 | 1:1 | 4:5
    public List<MediaItem> Media { get; set; } = new List<MediaItem>();
    public List<Track> Tracks { get; set; } = new List<Track>();

    [JsonIgnore] public double Duration { get; private set; }

    [JsonIgnore]
    public double AspectRatio
    {
        get
        {
            switch (Aspect)
            {
                case "9:16": return 9.0 / 16.0;
                case "1:1": return 1.0;
                case "4:5": return 4.0 / 5.0;
                default: return 16.0 / 9.0;
            }
        }
    }

    /// <summary>A new project: a text track on top, an overlay track, the main video track and one sound track.</summary>
    public static Project CreateEmpty()
    {
        var p = new Project();
        p.EnsureDefaultTracks();
        return p;
    }

    public void EnsureDefaultTracks()
    {
        if (Tracks.Count > 0) return;
        Tracks.Add(new Track { Kind = "text" });
        Tracks.Add(new Track { Kind = "video" });
        Tracks.Add(new Track { Kind = "video" });
        Tracks.Add(new Track { Kind = "audio" });
    }

    // ------------------------------------------------------------------ looking things up

    [JsonIgnore]
    public IEnumerable<ClipItem> AllClips => Tracks.SelectMany(t => t.Clips);

    [JsonIgnore]
    public IEnumerable<TextItem> AllTexts => Tracks.SelectMany(t => t.Texts);

    [JsonIgnore] public int ClipCount => Tracks.Sum(t => t.Clips.Count);
    [JsonIgnore] public bool HasContent => ClipCount > 0 || Tracks.Any(t => t.Texts.Count > 0);

    public MediaItem MediaOf(ClipItem clip)
    {
        return clip == null ? null : Media.FirstOrDefault(m => m.Id == clip.MediaId);
    }

    public Track TrackOf(ClipItem clip)
    {
        return Tracks.FirstOrDefault(t => t.Clips.Contains(clip));
    }

    public Track TrackOf(TextItem text)
    {
        return Tracks.FirstOrDefault(t => t.Texts.Contains(text));
    }

    /// <summary>Name shown in the track header: V1 is the main video track, V2 the one above it, A1 the first sound track...</summary>
    public string Label(Track track)
    {
        var index = Tracks.IndexOf(track);
        if (index < 0) return "";
        if (track.Kind == "video")
        {
            var below = Tracks.Skip(index + 1).Count(t => t.Kind == "video");
            return "V" + (below + 1);
        }
        var before = Tracks.Take(index).Count(t => t.Kind == track.Kind);
        return (track.Kind == "audio" ? "A" : "T") + (before + 1);
    }

    /// <summary>The main video track: the lowest one.</summary>
    public int MainVideoRow()
    {
        for (var i = Tracks.Count - 1; i >= 0; i--)
            if (Tracks[i].Kind == "video") return i;
        return -1;
    }

    public int FirstRow(string kind)
    {
        for (var i = 0; i < Tracks.Count; i++)
            if (Tracks[i].Kind == kind) return i;
        return -1;
    }

    public double EndOfTrack(Track track)
    {
        double end = 0;
        foreach (var c in track.Clips) end = Math.Max(end, c.End);
        foreach (var t in track.Texts) end = Math.Max(end, t.End);
        return end;
    }

    // ------------------------------------------------------------------ layout

    public void Layout()
    {
        double end = 0;
        foreach (var tr in Tracks)
        {
            tr.Clips.Sort((a, b) => a.Start.CompareTo(b.Start));
            tr.Texts.Sort((a, b) => a.Start.CompareTo(b.Start));
            foreach (var c in tr.Clips) end = Math.Max(end, c.End);
            foreach (var t in tr.Texts) end = Math.Max(end, t.End);
        }
        Duration = end;
    }

    /// <summary>
    /// Items on one track can't overlap. Given where you'd like to put something, this returns the closest
    /// start time where it fits (before or after the items that are in the way).
    /// </summary>
    public double FreeStart(Track track, object moving, double desired, double length)
    {
        desired = Math.Max(0, desired);
        var spans = new List<double[]>();
        foreach (var c in track.Clips) if (!ReferenceEquals(c, moving)) spans.Add(new[] { c.Start, c.End });
        foreach (var t in track.Texts) if (!ReferenceEquals(t, moving)) spans.Add(new[] { t.Start, t.End });

        bool Fits(double start)
        {
            foreach (var s in spans)
                if (start < s[1] - 1e-6 && start + length > s[0] + 1e-6) return false;
            return true;
        }

        if (Fits(desired)) return desired;
        var best = -1.0;
        var bestDistance = double.MaxValue;
        foreach (var s in spans)
        {
            foreach (var candidate in new[] { s[1], s[0] - length })
            {
                if (candidate < 0 || !Fits(candidate)) continue;
                var d = Math.Abs(candidate - desired);
                if (d < bestDistance) { bestDistance = d; best = candidate; }
            }
        }
        return best >= 0 ? best : desired;
    }

    /// <summary>True when something of this length would fit on the track at that start time.</summary>
    public bool IsFree(Track track, object moving, double start, double length)
    {
        return Math.Abs(FreeStart(track, moving, start, length) - start) < 1e-6;
    }

    // ------------------------------------------------------------------ saving

    static readonly JsonSerializerOptions Options = new JsonSerializerOptions { WriteIndented = true };

    public string ToJson()
    {
        return JsonSerializer.Serialize(this, Options);
    }

    public static Project FromJson(string json)
    {
        var p = JsonSerializer.Deserialize<Project>(json, Options) ?? new Project();
        p.EnsureDefaultTracks();
        p.Layout();
        return p;
    }
}
