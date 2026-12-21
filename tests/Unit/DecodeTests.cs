using System.Diagnostics;
using Jellyfin.Plugin.RecordingHealth;
using Xunit;

public class DecodeTests
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures");

    [Fact]
    public void ParsesRealFfmpegOutputFromADamagedRecording()
    {
        // Captured from FFmpeg 7.1 decoding a 480i broadcast sample with three corrupted regions.
        var log = new DecodeLog();
        foreach (var line in File.ReadLines(Path.Combine(Fixtures, "decode-damaged.log"))) log.Feed(line);
        Assert.Equal((720, 480, 29.97), (log.Width, log.Height, log.Fps));
        Assert.False(log.NoAudio);
        var (m, damage) = log.Result(audioChecked: true, exitCode: 0, expectedDuration: null);
        // 90 + 810 + 1080 concealed macroblocks; the 675 at 181 s falls in the ignored 5 s tail.
        Assert.Equal(1980L, m["patched_mbs"]);
        Assert.True((int)m["video_damaged_seconds"]! >= 2);
        Assert.True((long)m["transport_warnings"]! > 0);
        Assert.Equal(damage.Count, damage.Select(d => d[0]).Distinct().Count());
        Assert.All(damage, d => Assert.InRange(d[0], DecodeLog.EdgeStart, (double)m["duration_s"]! - DecodeLog.EdgeEnd));
        Assert.False(m.ContainsKey("incomplete"));
        Assert.InRange((long)m["frames_approx"]!, 5420, 5440); // 181.2 s from the first frame at 29.97 fps
    }

    [Fact]
    public void ShortDecodeAgainstExpectedDurationIsIncomplete()
    {
        var log = new DecodeLog();
        log.Feed("[Parsed_showinfo_1 @ 0x1] [info] n:   0 pts:  0 pts_time:0 duration: 1");
        log.Feed("[Parsed_showinfo_1 @ 0x1] [info] n:   1 pts:  90000 pts_time:100 duration: 1");
        var (m, _) = log.Result(true, 0, expectedDuration: 3600);
        Assert.True((bool)m["incomplete"]!);
        var (none, _) = new DecodeLog().Result(true, 0, null);
        Assert.StartsWith("nothing decoded", (string)none["error"]!);
    }

    [Fact]
    public void TimestampWrapIsContinuous()
    {
        var log = new DecodeLog();
        log.Feed("[Parsed_showinfo_1 @ 0x1] [info] n:   0 pts: 1 pts_time:95443.0 duration: 1");
        log.Feed("[Parsed_showinfo_1 @ 0x1] [info] n:   1 pts: 1 pts_time:2.5 duration: 1");
        Assert.InRange(log.Time, 3.21, 3.23); // 0.7175 s before the 95443.7175 s wrap + 2.5 s after
    }

    private static string? Ffmpeg() =>
        new[] { "/usr/lib/jellyfin-ffmpeg/ffmpeg", "/usr/bin/ffmpeg", "/usr/local/bin/ffmpeg" }.FirstOrDefault(File.Exists);

    [Fact]
    public async Task DecodesARealDamagedStreamWithFfmpeg()
    {
        // Real end-to-end check when FFmpeg is installed (CI installs it).
        if (Ffmpeg() is not string ffmpeg) return;
        var dir = Directory.CreateTempSubdirectory("rh-decode").FullName;
        var clean = Path.Combine(dir, "clean.ts");
        var make = Process.Start(ffmpeg, ["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=720x480:rate=30000/1001",
            "-f", "lavfi", "-i", "sine=frequency=440", "-t", "30", "-c:v", "mpeg2video", "-b:v", "6M", "-g", "15",
            "-c:a", "ac3", "-f", "mpegts", clean])!;
        await make.WaitForExitAsync();
        Assert.Equal(0, make.ExitCode);

        var (good, goodDamage) = await DecodeRunner.Analyze(ffmpeg, clean, 2, 30, CancellationToken.None);
        Assert.Equal(0, (int)good["video_damaged_seconds"]!);
        Assert.Empty(goodDamage);
        Assert.True((bool)good["audio_checked"]!);

        var damaged = Path.Combine(dir, "damaged.ts");
        var bytes = File.ReadAllBytes(clean);
        new Random(1).NextBytes(bytes.AsSpan(bytes.Length / 2, 40_000));
        File.WriteAllBytes(damaged, bytes);
        var (bad, badDamage) = await DecodeRunner.Analyze(ffmpeg, damaged, 2, 30, CancellationToken.None);
        Assert.True((int)bad["video_damaged_seconds"]! > 0);
        Assert.Contains(badDamage, d => d[0] is >= 12 and <= 18);
        Directory.Delete(dir, true);
    }
}
