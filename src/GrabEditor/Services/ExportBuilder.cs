using System.Globalization;
using GrabEditor.Models;

namespace GrabEditor.Services;

public class ExportOptions
{
    public string Output = "";
    public int Height = 1080;            // 0 means "fit a size limit"
    public string Quality = "balanced";  // fast | balanced | high
    public double TargetMb = 0;          // > 0: aim for this file size (Discord)
    public int Fps = 30;
}

public class ExportPlan
{
    public List<string> Args = new List<string>();
    public double Duration;
    public string Error = "";
    public int Width;
    public int Height;
}

/// <summary>
/// Turns the whole project into one ffmpeg command: every video / picture track is laid over the one below it
/// (position, size, turn, see-through), every sound is mixed, then the text is drawn on top.
/// </summary>
public static class ExportBuilder
{
    static string N(double v)
    {
        return v.ToString("0.###", CultureInfo.InvariantCulture);
    }

    static int Even(double v)
    {
        var i = (int)Math.Round(v);
        return i % 2 == 0 ? i : i + 1;
    }

    /// <summary>One atempo filter only works between 0.5 and 2, so bigger changes are chained.</summary>
    static string Atempo(double speed)
    {
        if (Math.Abs(speed - 1.0) < 0.001) return "";
        var parts = new List<string>();
        var s = speed;
        while (s > 2.0) { parts.Add("atempo=2"); s /= 2.0; }
        while (s < 0.5) { parts.Add("atempo=0.5"); s /= 0.5; }
        parts.Add("atempo=" + N(s));
        return string.Join(",", parts);
    }

    static string Volume(double v)
    {
        return v > 1.0 ? "volume=" + N(v) + ",alimiter=limit=0.95" : "volume=" + N(v);
    }

    /// <summary>Escapes a path for use inside a quoted ffmpeg filter option.</summary>
    static string FfPath(string p)
    {
        return p.Replace('\\', '/').Replace(":", "\\:").Replace("'", "'\\''");
    }

    static string FindFont()
    {
        var dir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        foreach (var name in new[] { "segoeuib.ttf", "segoeui.ttf", "arialbd.ttf", "arial.ttf", "tahoma.ttf" })
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    static string Hex(string color)
    {
        var c = (color ?? "#FFFFFF").TrimStart('#');
        return c.Length == 6 ? "0x" + c : "0xFFFFFF";
    }

    class Source
    {
        public ClipItem Clip;
        public Track Track;
        public MediaItem Media;
        public int Input;
        public bool Video;
        public bool Audio;
    }

    public static ExportPlan Build(Project p, ExportOptions o, string workDir)
    {
        var plan = new ExportPlan();
        p.Layout();
        plan.Duration = p.Duration;
        if (p.ClipCount == 0 || p.Duration <= 0)
        {
            plan.Error = "The timeline is empty.";
            return plan;
        }

        var height = o.Height > 0 ? o.Height : 720;
        var h = Even(height);
        var w = Even(height * p.AspectRatio);
        plan.Width = w;
        plan.Height = h;
        var fps = o.Fps;

        // ---- which clips are needed, and as what
        var sources = new List<Source>();
        var inputArgs = new List<string>();
        var inputCount = 0;
        for (var row = p.Tracks.Count - 1; row >= 0; row--)          // bottom track first
        {
            var tr = p.Tracks[row];
            if (tr.Kind == "text") continue;
            foreach (var c in tr.Clips)
            {
                var m = p.MediaOf(c);
                var wantsVideo = tr.Kind == "video" && !tr.Hidden;
                var wantsAudio = m != null && m.HasAudio && !tr.Muted && !m.IsImage && c.Volume > 0.001;
                if (!wantsVideo && !wantsAudio) continue;
                if (m == null || !File.Exists(m.Path))
                {
                    plan.Error = "A file is missing: " + (m != null ? m.Name : "unknown") + ". Put it back where it was, or remove the clip.";
                    return plan;
                }
                if (m.IsImage)
                {
                    inputArgs.AddRange(new[] { "-loop", "1", "-framerate", fps.ToString(CultureInfo.InvariantCulture), "-t", N(c.Length + 0.5), "-i", m.Path });
                }
                else
                {
                    inputArgs.AddRange(new[] { "-i", m.Path });
                }
                sources.Add(new Source { Clip = c, Track = tr, Media = m, Input = inputCount++, Video = wantsVideo, Audio = wantsAudio });
            }
        }

        var graph = new StringBuilder();

        // ---- picture: a black canvas, then every layer laid on top, lowest track first
        graph.Append("color=c=black:s=" + w + "x" + h + ":r=" + fps + ":d=" + N(p.Duration) + "[base];");
        var current = "base";
        var layer = 0;
        foreach (var s in sources.Where(x => x.Video))
        {
            var c = s.Clip;
            var speed = c.Speed > 0 ? c.Speed : 1.0;
            var chain = new List<string>();
            if (s.Media.IsImage)
            {
                chain.Add("setpts=PTS-STARTPTS");
            }
            else
            {
                chain.Add("trim=start=" + N(c.In) + ":end=" + N(c.Out));
                chain.Add("setpts=(PTS-STARTPTS)/" + N(speed));
            }
            chain.Add("fps=" + fps);
            if (c.Fill)
            {
                chain.Add("scale=" + w + ":" + h + ":force_original_aspect_ratio=increase");
                chain.Add("crop=" + w + ":" + h);
            }
            else
            {
                chain.Add("scale=" + w + ":" + h + ":force_original_aspect_ratio=decrease");
            }
            chain.Add("format=rgba");
            if (Math.Abs(c.Scale - 1.0) > 0.001)
                chain.Add("scale=iw*" + N(c.Scale) + ":ih*" + N(c.Scale));
            if (c.FlipH) chain.Add("hflip");
            if (Math.Abs(c.Rotation) > 0.01)
            {
                var angle = N(c.Rotation) + "*PI/180";
                chain.Add("rotate=" + angle + ":ow=rotw(" + angle + "):oh=roth(" + angle + "):c=none");
            }
            if (c.Opacity < 0.999) chain.Add("colorchannelmixer=aa=" + N(c.Opacity));
            if (c.FadeIn > 0.01) chain.Add("fade=t=in:st=0:d=" + N(c.FadeIn) + ":alpha=1");
            if (c.FadeOut > 0.01) chain.Add("fade=t=out:st=" + N(Math.Max(0, c.Length - c.FadeOut)) + ":d=" + N(c.FadeOut) + ":alpha=1");
            chain.Add("setpts=PTS+" + N(c.Start) + "/TB");

            graph.Append("[" + s.Input + ":v:0]" + string.Join(",", chain) + "[L" + layer + "];");

            var next = "o" + layer;
            graph.Append("[" + current + "][L" + layer + "]overlay=x=(W-w)/2+" + N(c.X * w) + ":y=(H-h)/2+" + N(c.Y * h) +
                         ":enable='between(t," + N(c.Start) + "," + N(c.End) + ")':eof_action=pass:format=auto[" + next + "];");
            current = next;
            layer++;
        }
        graph.Append("[" + current + "]format=yuv420p[vc];");

        // ---- sound: every clip is cut, sped up, turned up or down, faded and delayed to where it starts, then mixed
        var audioLabels = new List<string>();
        foreach (var s in sources.Where(x => x.Audio))
        {
            var c = s.Clip;
            var speed = c.Speed > 0 ? c.Speed : 1.0;
            var parts = new List<string>
            {
                "[" + s.Input + ":a:0]atrim=start=" + N(c.In) + ":end=" + N(c.Out),
                "asetpts=PTS-STARTPTS",
            };
            var tempo = Atempo(speed);
            if (tempo != "") parts.Add(tempo);
            if (Math.Abs(c.Volume - 1.0) > 0.001) parts.Add(Volume(c.Volume));
            if (c.FadeIn > 0.01) parts.Add("afade=t=in:st=0:d=" + N(c.FadeIn));
            if (c.FadeOut > 0.01) parts.Add("afade=t=out:st=" + N(Math.Max(0, c.Length - c.FadeOut)) + ":d=" + N(c.FadeOut));
            var ms = (int)Math.Round(c.Start * 1000);
            if (ms > 0) parts.Add("adelay=" + ms + ":all=1");
            parts.Add("aresample=48000");
            parts.Add("aformat=sample_fmts=fltp:channel_layouts=stereo");
            var label = "A" + audioLabels.Count;
            graph.Append(string.Join(",", parts) + "[" + label + "];");
            audioLabels.Add(label);
        }
        if (audioLabels.Count == 0)
            graph.Append("anullsrc=r=48000:cl=stereo:d=" + N(p.Duration) + "[aout];");
        else if (audioLabels.Count == 1)
            graph.Append("[" + audioLabels[0] + "]anull[aout];");
        else
            graph.Append(string.Join("", audioLabels.Select(l => "[" + l + "]")) +
                         "amix=inputs=" + audioLabels.Count + ":duration=longest:normalize=0[aout];");

        // ---- text on top of everything
        var drawtexts = new List<string>();
        var font = FindFont();
        var textIndex = 0;
        foreach (var tr in p.Tracks.Where(t => t.Kind == "text"))
        {
            foreach (var t in tr.Texts)
            {
                if (string.IsNullOrWhiteSpace(t.Text) || t.Start >= p.Duration) continue;
                if (font == null)
                {
                    plan.Error = "No font was found on this PC, so text can't be added to the video.";
                    return plan;
                }
                var file = Path.Combine(workDir, "text" + (textIndex++) + ".txt");
                File.WriteAllText(file, t.Text, new UTF8Encoding(false));
                var size = Math.Max(8, (int)Math.Round(h * t.Size / 100.0));
                string y;
                switch (t.Position)
                {
                    case "top": y = "h*0.08"; break;
                    case "center": y = "(h-text_h)/2"; break;
                    default: y = "h-text_h-h*0.08"; break;
                }
                var look = t.Box
                    ? "box=1:boxcolor=black@0.55:boxborderw=" + Math.Max(4, size / 4)
                    : "borderw=" + Math.Max(2, size / 16) + ":bordercolor=black@0.85";
                drawtexts.Add("drawtext=fontfile='" + FfPath(font) + "':textfile='" + FfPath(file) + "':expansion=none" +
                              ":fontsize=" + size + ":fontcolor=" + Hex(t.Color) + ":" + look +
                              ":x=(w-text_w)/2:y=" + y +
                              ":enable='between(t," + N(t.Start) + "," + N(Math.Min(t.End, p.Duration)) + ")'");
            }
        }
        graph.Append("[vc]" + (drawtexts.Count > 0 ? string.Join(",", drawtexts) : "null") + "[vout]");

        var graphFile = Path.Combine(workDir, "graph.txt");
        File.WriteAllText(graphFile, graph.ToString(), new UTF8Encoding(false));

        var a = new List<string> { "-y", "-hide_banner", "-nostats", "-progress", "pipe:1" };
        a.AddRange(inputArgs);
        a.AddRange(new[] { "-filter_complex_script", graphFile, "-map", "[vout]", "-map", "[aout]" });

        if (o.TargetMb > 0 && plan.Duration > 0)
        {
            // aim for a file size: work out the video bitrate that fits, leaving room for the sound
            var totalKbps = o.TargetMb * 1024 * 1024 * 8 * 0.92 / plan.Duration / 1000.0;
            var videoKbps = Math.Max(150, (int)(totalKbps - 128));
            a.AddRange(new[]
            {
                "-c:v", "libx264", "-preset", "medium", "-b:v", videoKbps + "k",
                "-maxrate", (int)(videoKbps * 1.15) + "k", "-bufsize", (videoKbps * 2) + "k",
            });
            a.AddRange(new[] { "-c:a", "aac", "-b:a", "128k" });
        }
        else
        {
            string preset, crf;
            switch (o.Quality)
            {
                case "fast": preset = "ultrafast"; crf = "23"; break;
                case "high": preset = "medium"; crf = "18"; break;
                default: preset = "veryfast"; crf = "20"; break;
            }
            a.AddRange(new[] { "-c:v", "libx264", "-preset", preset, "-crf", crf });
            a.AddRange(new[] { "-c:a", "aac", "-b:a", "192k" });
        }
        a.AddRange(new[]
        {
            "-pix_fmt", "yuv420p", "-r", fps.ToString(CultureInfo.InvariantCulture),
            "-t", N(plan.Duration), "-movflags", "+faststart", o.Output,
        });
        plan.Args = a;
        return plan;
    }
}
