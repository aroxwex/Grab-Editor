using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using GrabEditor.Models;

namespace GrabEditor.Services;

/// <summary>
/// Looks inside media files, makes thumbnails, sound waves and small "proxy" copies for smooth playback.
/// Everything made here lives in data/cache and is only for preview: exports always use the originals.
/// </summary>
public static class MediaService
{
    static readonly HashSet<string> ImageExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" };

    static readonly HashSet<string> NativeAudioExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".m4a", ".aac", ".wma" };

    public static bool IsImageFile(string path) => ImageExt.Contains(Path.GetExtension(path));

    public static string CacheDir(string id) => Path.Combine(AppPaths.CacheDir, id);
    public static string ThumbPath(string id) => Path.Combine(CacheDir(id), "thumb.jpg");
    public static string WavePath(string id) => Path.Combine(CacheDir(id), "wave.png");

    public static string ProxyPath(MediaItem m)
    {
        return Path.Combine(CacheDir(m.Id), m.IsAudioFile ? "proxy.m4a" : "proxy.mp4");
    }

    public static string MakeId(string path)
    {
        var fi = new FileInfo(path);
        var raw = path.ToLowerInvariant() + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
        using var sha = SHA1.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).Substring(0, 16).ToLowerInvariant();
    }

    static string Str(JsonElement e, string key)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString() ?? "";
        return "";
    }

    static double Num(JsonElement e, string key)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(key, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return d;
        return 0;
    }

    /// <summary>Reads kind, length, size and streams. Returns null when the file can't be used.</summary>
    public static async Task<MediaItem> ProbeAsync(string path)
    {
        var ffprobe = Tools.Find("ffprobe");
        if (ffprobe == null || !File.Exists(path)) return null;
        try
        {
            var r = await Proc.RunAsync(ffprobe, new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path });
            if (r.Code != 0) return null;
            using var doc = JsonDocument.Parse(r.Out);
            var root = doc.RootElement;

            string vcodec = "", acodec = "";
            int w = 0, h = 0;
            bool hasV = false, hasA = false;
            double streamDuration = 0;
            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in streams.EnumerateArray())
                {
                    var type = Str(s, "codec_type");
                    if (type == "video" && !hasV)
                    {
                        if (s.TryGetProperty("disposition", out var disp) && Num(disp, "attached_pic") > 0) continue;   // cover art
                        hasV = true;
                        vcodec = Str(s, "codec_name");
                        w = (int)Num(s, "width");
                        h = (int)Num(s, "height");
                        streamDuration = Num(s, "duration");
                    }
                    else if (type == "audio" && !hasA)
                    {
                        hasA = true;
                        acodec = Str(s, "codec_name");
                    }
                }
            }

            var ext = Path.GetExtension(path).ToLowerInvariant();
            var duration = root.TryGetProperty("format", out var fmt) ? Num(fmt, "duration") : 0;
            if (duration <= 0) duration = streamDuration;

            if (ImageExt.Contains(ext))
            {
                if (!hasV) return null;
                return new MediaItem
                {
                    Id = MakeId(path), Path = path, Name = Path.GetFileName(path), Kind = "image",
                    Duration = 5, Width = w, Height = h, HasAudio = false, NeedsProxy = false,
                };
            }

            if (!hasV)
            {
                if (!hasA || duration <= 0) return null;
                return new MediaItem
                {
                    Id = MakeId(path), Path = path, Name = Path.GetFileName(path), Kind = "audio",
                    Duration = duration, HasAudio = true, NeedsProxy = !NativeAudioExt.Contains(ext),
                };
            }

            if (duration <= 0) return null;
            var nativeContainer = ext == ".mp4" || ext == ".m4v" || ext == ".mov";
            var nativeVideo = vcodec == "h264";
            var nativeAudio = acodec == "" || acodec == "aac" || acodec == "mp3";
            return new MediaItem
            {
                Id = MakeId(path), Path = path, Name = Path.GetFileName(path), Kind = "video",
                Duration = duration, HasAudio = hasA, Width = w, Height = h,
                NeedsProxy = !(nativeContainer && nativeVideo && nativeAudio) || w > 3840,
            };
        }
        catch
        {
            return null;
        }
    }

    public static async Task<bool> MakeThumbAsync(MediaItem m)
    {
        if (m.IsAudioFile) return false;
        var thumb = ThumbPath(m.Id);
        if (File.Exists(thumb)) return true;
        var ff = Tools.Find("ffmpeg");
        if (ff == null || !File.Exists(m.Path)) return false;
        try
        {
            Directory.CreateDirectory(CacheDir(m.Id));
            var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
            if (!m.IsImage) { args.Add("-ss"); args.Add(Fmt.Hms(Math.Min(1.0, m.Duration / 3))); }
            args.AddRange(new[] { "-i", m.Path, "-frames:v", "1", "-vf", "scale=-2:120", "-q:v", "4", thumb });
            var r = await Proc.RunAsync(ff, args);
            return r.Code == 0 && File.Exists(thumb);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>A picture of the sound wave, drawn inside sound clips on the timeline.</summary>
    public static async Task<bool> MakeWaveAsync(MediaItem m)
    {
        if (!m.HasAudio) return false;
        var wave = WavePath(m.Id);
        if (File.Exists(wave)) return true;
        var ff = Tools.Find("ffmpeg");
        if (ff == null || !File.Exists(m.Path)) return false;
        try
        {
            Directory.CreateDirectory(CacheDir(m.Id));
            var r = await Proc.RunAsync(ff, new[]
            {
                "-y", "-hide_banner", "-loglevel", "error", "-i", m.Path,
                "-filter_complex", "aformat=channel_layouts=mono,showwavespic=s=2000x120:colors=0xB4B4B4",
                "-frames:v", "1", wave,
            });
            return r.Code == 0 && File.Exists(wave);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Where the player should read this media from. Empty while a proxy is still being made.</summary>
    public static string PreviewPath(MediaItem m)
    {
        if (m == null) return "";
        var proxy = ProxyPath(m);
        if (File.Exists(proxy)) return proxy;
        return m.NeedsProxy || !File.Exists(m.Path) ? "" : m.Path;
    }

    /// <summary>Makes a small copy for smooth playback. Returns an empty string on success, otherwise the reason.</summary>
    public static async Task<string> MakeProxyAsync(MediaItem m, CancellationToken ct, Action<double?> progress)
    {
        var proxy = ProxyPath(m);
        if (File.Exists(proxy)) return "";
        var ff = Tools.Find("ffmpeg");
        if (ff == null) return "ffmpeg not found.";
        if (!File.Exists(m.Path)) return "The file is missing.";

        var needed = m.Duration * (m.IsAudioFile ? 20000.0 : 250000.0) + 200000000.0;
        var free = DiskSpace.FreeBytes(AppPaths.CacheDir);
        if (free >= 0 && free < needed)
            return "Not enough free disk space for the preview copy (about " + Fmt.Size(needed) + " needed, " + Fmt.Size(free) + " free).";

        var part = Path.Combine(CacheDir(m.Id), "proxy.part" + Path.GetExtension(proxy));
        try
        {
            Directory.CreateDirectory(CacheDir(m.Id));
            var args = new List<string> { "-y", "-hide_banner", "-nostats", "-progress", "pipe:1", "-i", m.Path };
            if (m.IsAudioFile)
                args.AddRange(new[] { "-vn", "-c:a", "aac", "-b:a", "128k", "-ac", "2" });
            else
                args.AddRange(new[]
                {
                    "-vf", "scale=-2:540", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "28", "-pix_fmt", "yuv420p",
                    "-c:a", "aac", "-b:a", "128k", "-ac", "2", "-movflags", "+faststart",
                });
            args.Add(part);

            using var p = Process.Start(Proc.Info(ff, args));
            using var reg = ct.Register(() => Proc.Kill(p));
            var errTask = p.StandardError.ReadToEndAsync();
            string line;
            while ((line = await p.StandardOutput.ReadLineAsync()) != null)
            {
                if (!line.StartsWith("out_time_us=")) continue;
                if (double.TryParse(line.Substring(12), NumberStyles.Float, CultureInfo.InvariantCulture, out var us) && m.Duration > 0)
                    progress?.Invoke(Math.Min(us / 1000000.0 / m.Duration, 0.99));
            }
            await p.WaitForExitAsync();
            await errTask;
            if (ct.IsCancellationRequested) { try { File.Delete(part); } catch { } return "Cancelled."; }
            if (p.ExitCode != 0 || !File.Exists(part)) { try { File.Delete(part); } catch { } return "Couldn't make the preview copy."; }
            File.Move(part, proxy, true);
            return "";
        }
        catch (Exception ex)
        {
            try { File.Delete(part); } catch { }
            return ex.Message;
        }
    }

    /// <summary>Removes cache folders that haven't been touched for a while.</summary>
    public static void CleanOldCache(int days)
    {
        try
        {
            if (!Directory.Exists(AppPaths.CacheDir)) return;
            foreach (var dir in Directory.GetDirectories(AppPaths.CacheDir))
            {
                if (DateTime.Now - Directory.GetLastWriteTime(dir) > TimeSpan.FromDays(days))
                {
                    try { Directory.Delete(dir, true); } catch { }
                }
            }
        }
        catch
        {
            // best effort
        }
    }

    public static void TouchCache(string id)
    {
        try { var d = CacheDir(id); if (Directory.Exists(d)) Directory.SetLastWriteTime(d, DateTime.Now); } catch { }
    }

    public static double CacheBytes()
    {
        double total = 0;
        try
        {
            if (!Directory.Exists(AppPaths.CacheDir)) return 0;
            foreach (var f in new DirectoryInfo(AppPaths.CacheDir).GetFiles("*", SearchOption.AllDirectories)) total += f.Length;
        }
        catch { }
        return total;
    }

    public static void ClearCache()
    {
        try { if (Directory.Exists(AppPaths.CacheDir)) Directory.Delete(AppPaths.CacheDir, true); } catch { }
    }
}
