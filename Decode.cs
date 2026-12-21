using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.RecordingHealth;

// Full-decode damage analysis, ported from the original study's dvrdecode.py. FFmpeg decodes every
// frame; decoder error reports are placed on the timeline using one time-stamped frame per second.
// Results use the same metric names as the imported scans, so the dashboard shows both alike.

/// <summary>Parses FFmpeg's stderr (-loglevel repeat+level+info) into per-second damage.</summary>
public sealed partial class DecodeLog
{
    public const int EdgeStart = 2, EdgeEnd = 5;   // recordings start mid-GOP and end mid-packet
    private const double Wrap = 8589934592.0 / 90000; // MPEG timestamps wrap every ~26.5 h

    private static readonly HashSet<string> VideoCodecs = ["mpeg2video", "mpegvideo", "mpeg1video", "h264", "hevc"];
    private static readonly HashSet<string> AudioCodecs = ["ac3", "eac3", "mp2", "mp2float", "mp3", "mp3float", "aac", "aac_latm"];

    [GeneratedRegex(@"^\[([^\]]+?) @ 0x[0-9a-f]+\] ")] private static partial Regex Prefix();
    [GeneratedRegex(@"^\[([a-z]+)\] ")] private static partial Regex Level();
    [GeneratedRegex(@"\bn:\s*(\d+)\s+pts:\s*(-?\d+)\s+pts_time:\s*(-?[\d.]+)")] private static partial Regex ShowInfo();
    [GeneratedRegex(@"concealing (\d+) DC")] private static partial Regex Conceal();
    [GeneratedRegex(@"Video: .*?\b(\d{3,4})x(\d{3,4})\b")] private static partial Regex Size();
    [GeneratedRegex(@"\b(\d+(?:\.\d+)?) fps\b")] private static partial Regex FpsPattern();

    // second -> [concealed macroblocks, other video errors, audio errors, transport warnings]
    private readonly SortedDictionary<long, long[]> _seconds = new();
    private readonly Dictionary<string, int> _other = new();
    private double? _first, _lastRaw;
    private double _wrap, _time;
    private bool _sizeKnown;

    public int Marks { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public double Fps { get; private set; }
    public bool NoAudio { get; private set; }
    public bool FilterBroke => _other.Keys.Any(k => k.StartsWith("fc#", StringComparison.Ordinal) || k.Contains("graph", StringComparison.Ordinal) || k.Contains("filter", StringComparison.OrdinalIgnoreCase));

    /// <summary>Media time of the last time-stamped frame (seconds from the first frame).</summary>
    public double Time => _time;

    public void Feed(string line)
    {
        var components = new List<string>();
        for (var m = Prefix().Match(line); m.Success; m = Prefix().Match(line))
        {
            components.Add(m.Groups[1].Value);
            line = line[m.Length..];
        }

        string? level = null;
        var lm = Level().Match(line);
        if (lm.Success)
        {
            level = lm.Groups[1].Value;
            line = line[lm.Length..];
        }

        if (components.Any(c => c.StartsWith("Parsed_showinfo", StringComparison.Ordinal)))
        {
            var s = ShowInfo().Match(line);
            if (!s.Success) return;
            var pt = double.Parse(s.Groups[3].Value, CultureInfo.InvariantCulture);
            if (_lastRaw is double last && pt < last - Wrap / 2) _wrap += Wrap;
            _lastRaw = pt;
            _first ??= pt + _wrap;
            _time = Math.Max(0, pt + _wrap - _first.Value);
            Marks++;
            return;
        }

        if (!_sizeKnown && line.Contains("Video:", StringComparison.Ordinal))
        {
            var z = Size().Match(line);
            if (z.Success)
            {
                _sizeKnown = true;
                Width = int.Parse(z.Groups[1].Value, CultureInfo.InvariantCulture);
                Height = int.Parse(z.Groups[2].Value, CultureInfo.InvariantCulture);
                var f = FpsPattern().Match(line);
                if (f.Success) Fps = double.Parse(f.Groups[1].Value, CultureInfo.InvariantCulture);
            }

            return;
        }

        if (line.Contains("matches no streams", StringComparison.Ordinal)) NoAudio = true;
        var kind = Kind(components);
        var second = (long)Math.Floor(_time);
        if (kind == "video" && Conceal().Match(line) is { Success: true } c)
        {
            Bucket(second)[0] += long.Parse(c.Groups[1].Value, CultureInfo.InvariantCulture);
            return;
        }

        if (level is not ("error" or "warning" or "fatal" or "panic") || line.StartsWith("Invalid frame dimensions 0x0", StringComparison.Ordinal)) return;
        switch (kind)
        {
            case "video": Bucket(second)[1]++; break;
            case "audio": Bucket(second)[2]++; break;
            case "transport": Bucket(second)[3]++; break;
            default:
                var key = string.Join('/', components) + ": " + line[..Math.Min(70, line.Length)];
                if (_other.Count < 50 || _other.ContainsKey(key)) _other[key] = _other.GetValueOrDefault(key) + 1;
                break;
        }
    }

    private long[] Bucket(long second)
    {
        if (!_seconds.TryGetValue(second, out var b)) _seconds[second] = b = new long[4];
        return b;
    }

    private static string? Kind(List<string> components)
    {
        for (var i = components.Count - 1; i >= 0; i--)
        {
            var name = Regex.Split(components[i], "[/:]")[^1].ToLowerInvariant();
            if (name == "mpegts" || name.StartsWith("in#", StringComparison.Ordinal)) return "transport";
            if (VideoCodecs.Contains(name) || name.Contains("video", StringComparison.Ordinal) || name.Contains("mpeg-2", StringComparison.Ordinal)) return "video";
            if (AudioCodecs.Contains(name) || name.Contains("audio", StringComparison.Ordinal) || name.Contains("ac-3", StringComparison.Ordinal)) return "audio";
        }

        return null;
    }

    /// <summary>Summary metrics (same names as the imported scans) and per-second damage rows.</summary>
    public (Dictionary<string, object?> Metrics, List<long[]> Damage) Result(bool audioChecked, int exitCode, double? expectedDuration)
    {
        var duration = _time + 1.0;
        var keep = _seconds.Where(s => s.Key >= EdgeStart && s.Key < duration - EdgeEnd).ToDictionary(s => s.Key, s => s.Value);
        var video = keep.Where(s => s.Value[0] > 0 || s.Value[1] > 0).Select(s => s.Key).OrderBy(s => s).ToList();
        var audio = keep.Where(s => s.Value[2] > 0).Select(s => s.Key).ToList();
        var perMinute = video.GroupBy(s => s / 60).ToDictionary(g => g.Key, g => g.Count());
        int longest = 0, run = 0;
        long? previous = null;
        foreach (var s in video)
        {
            run = previous == s - 1 ? run + 1 : 1;
            longest = Math.Max(longest, run);
            previous = s;
        }

        var blocksPerFrame = Width > 0 && Height > 0 ? Math.Ceiling(Width / 16.0) * Math.Ceiling(Height / 16.0) : 0;
        var frames = Fps > 0 ? Math.Round(duration * Fps) : 0;
        var patched = keep.Values.Sum(v => v[0]);
        var metrics = new Dictionary<string, object?>
        {
            ["resolution"] = Width + "x" + Height,
            ["duration_s"] = Math.Round(duration, 1),
            ["frames_approx"] = (long)frames,
            ["patched_mbs"] = patched,
            ["patched_pct"] = frames > 0 && blocksPerFrame > 0 ? Math.Round(100.0 * patched / (frames * blocksPerFrame), 4) : null,
            ["video_error_lines"] = keep.Values.Sum(v => v[1]),
            ["audio_errors"] = keep.Values.Sum(v => v[2]),
            ["transport_warnings"] = keep.Values.Sum(v => v[3]),
            ["video_damaged_seconds"] = video.Count,
            ["audio_damaged_seconds"] = audio.Count,
            ["minutes"] = Math.Max(1, (int)Math.Ceiling(duration / 60)),
            ["minutes_damaged"] = perMinute.Count,
            ["minutes_heavy"] = perMinute.Values.Count(n => n >= 10),
            ["longest_damaged_run_s"] = longest,
            ["other_messages"] = _other.OrderByDescending(kv => kv.Value).Take(5).ToDictionary(kv => kv.Key, kv => kv.Value),
            ["ffmpeg_exit"] = exitCode,
            ["no_audio_track"] = NoAudio,
            ["audio_checked"] = audioChecked,
            ["damage_truncated"] = false,
            ["analyzer"] = "plugin-decode-1"
        };

        if (Marks == 0) metrics["error"] = "nothing decoded (ffmpeg exit " + exitCode + ")";
        else if (exitCode != 0 || (expectedDuration is double expected && duration < expected - 10))
        {
            // The decoder gave up early: findings so far are real, but this is not a clean bill.
            metrics["incomplete"] = true;
            metrics["stopped_at_s"] = Math.Round(_time, 1);
        }

        var damage = video.Union(audio).OrderBy(s => s).Select(s => new[] { s, keep[s][0], keep[s][1], keep[s][2], keep[s][3] }).ToList();
        return (metrics, damage);
    }
}

/// <summary>Runs FFmpeg over a recording at idle priority and feeds its log to <see cref="DecodeLog"/>.</summary>
public static class DecodeRunner
{
    public static IReadOnlyList<string> Arguments(string input, bool audio, int threads) =>
    [
        "-hide_banner", "-nostdin", "-nostats", "-loglevel", "repeat+level+info", "-threads", threads.ToString(CultureInfo.InvariantCulture),
        "-max_error_rate", "1.0", "-reinit_filter", "0",
        "-i", input,
        // Decode every frame; time-stamp one frame per second; audio decodes into a discard sink.
        "-filter_complex", "[0:v:0]select=isnan(prev_selected_t)+gte(t-prev_selected_t\\,1),showinfo,setpts=N/TB[v]" + (audio ? ";[0:a:0]anullsink" : string.Empty),
        "-map", "[v]", "-f", "null", "-"
    ];

    /// <param name="stall">Kill FFmpeg when no frame has been time-stamped for this long.</param>
    public static async Task<(DecodeLog Log, int Exit)> RunOnce(string ffmpeg, string input, bool audio, int threads, TimeSpan stall, CancellationToken ct)
    {
        var log = new DecodeLog();
        var start = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in Arguments(input, audio, threads)) start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start");
        try
        {
            process.PriorityClass = ProcessPriorityClass.Idle;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            // Lowering priority is best effort.
        }

        process.StandardInput.Close();
        var drainOut = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct);
        var lastMarks = -1;
        var stalled = false;
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watchdog.CancelAfter(stall);
        try
        {
            while (await process.StandardError.ReadLineAsync(watchdog.Token).ConfigureAwait(false) is string line)
            {
                log.Feed(line);
                if (log.Marks != lastMarks)
                {
                    lastMarks = log.Marks;
                    watchdog.CancelAfter(stall); // progress: restart the stall timer
                }
            }
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            if (ct.IsCancellationRequested) throw;
            stalled = true;
        }

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await drainOut.ConfigureAwait(false);
        return (log, stalled ? -1 : process.ExitCode);
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>Decode with audio; retry video-only when the audio track is missing or broke the filters.</summary>
    public static async Task<(Dictionary<string, object?> Metrics, List<long[]> Damage)> Analyze(
        string ffmpeg, string input, int threads, double? expectedDuration, CancellationToken ct, TimeSpan? stall = null)
    {
        var limit = stall ?? TimeSpan.FromMinutes(10);
        var (log, exit) = await RunOnce(ffmpeg, input, audio: true, threads, limit, ct).ConfigureAwait(false);
        var audioChecked = !log.NoAudio;
        if ((log.NoAudio && log.Marks == 0) || (exit != 0 && log.FilterBroke))
        {
            var (retry, retryExit) = await RunOnce(ffmpeg, input, audio: false, threads, limit, ct).ConfigureAwait(false);
            if (retry.Marks >= log.Marks)
            {
                (log, exit, audioChecked) = (retry, retryExit, false);
            }
        }

        return log.Result(audioChecked, exit, expectedDuration);
    }
}
