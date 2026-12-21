using Jellyfin.Plugin.RecordingHealth;
using Microsoft.Data.Sqlite;
using Xunit;

public class TransportTests
{
    private const int Pmt = 0x100, Video = 0x101, Audio = 0x102;

    /// <summary>Builds a synthetic single-program transport stream.</summary>
    private sealed class Stream
    {
        private readonly List<byte[]> _packets = new();
        private readonly Dictionary<int, int> _cc = new();
        public long Pcr { get; set; } = 1_000L * 27_000_000; // arbitrary non-zero start

        public Stream Tables()
        {
            _packets.Add(Section(0, 0x00, [0x00, 0x01, (byte)(0xE0 | Pmt >> 8), (byte)(Pmt & 0xFF)]));
            _packets.Add(Section(Pmt, 0x02, [
                (byte)(0xE0 | Video >> 8), (byte)(Video & 0xFF), 0xF0, 0x00,
                0x02, (byte)(0xE0 | Video >> 8), (byte)(Video & 0xFF), 0xF0, 0x00,
                0x81, (byte)(0xE0 | Audio >> 8), (byte)(Audio & 0xFF), 0xF0, 0x00]));
            return this;
        }

        private byte[] Section(int pid, byte table, byte[] body)
        {
            var p = Header(pid, payload: true, start: true);
            var length = 5 + body.Length + 4;
            byte[] section = [0x00, table, (byte)(0xB0 | length >> 8), (byte)(length & 0xFF), 0x00, 0x01, 0xC1, 0x00, 0x00];
            section.CopyTo(p, 4);
            body.CopyTo(p, 4 + section.Length);
            return p;
        }

        private byte[] Header(int pid, bool payload, bool start = false)
        {
            var p = new byte[188];
            Array.Fill(p, (byte)0xFF);
            p[0] = 0x47;
            p[1] = (byte)((start ? 0x40 : 0) | pid >> 8);
            p[2] = (byte)(pid & 0xFF);
            var cc = _cc.GetValueOrDefault(pid);
            p[3] = (byte)((payload ? 0x10 : 0x00) | cc);
            if (payload) _cc[pid] = (cc + 1) & 0xF;
            return p;
        }

        /// <summary>Video packet carrying a PCR, advancing the clock by the given seconds first.</summary>
        public Stream Clock(double advance, bool discontinuity = false)
        {
            Pcr += (long)Math.Round(advance * 27_000_000);
            var p = Header(Video, payload: true);
            p[3] |= 0x20;
            p[4] = 7;
            p[5] = (byte)(0x10 | (discontinuity ? 0x80 : 0));
            var b = Pcr / 300 % (1L << 33);
            var e = Pcr % 300;
            p[6] = (byte)(b >> 25); p[7] = (byte)(b >> 17); p[8] = (byte)(b >> 9); p[9] = (byte)(b >> 1);
            p[10] = (byte)((b & 1) << 7 | 0x7E | (int)(e >> 8)); p[11] = (byte)(e & 0xFF);
            _packets.Add(p);
            return this;
        }

        public Stream Data(int pid = Audio, int count = 3)
        {
            for (var i = 0; i < count; i++) _packets.Add(Header(pid, payload: true));
            return this;
        }

        /// <summary>Ten packets per 40 ms of clock, for the given duration.</summary>
        public Stream Play(double seconds)
        {
            for (var t = 0.0; t < seconds; t += 0.04) Clock(0.04).Data();
            return this;
        }

        public Stream Skip(int pid) { _cc[pid] = (_cc.GetValueOrDefault(pid) + 1) & 0xF; return this; }

        public Stream Raw(byte[] bytes) { _packets.Add(bytes); return this; }

        public Stream Last(Action<byte[]> change) { change(_packets[^1]); return this; }

        public Stream Repeat() { _packets.Add((byte[])_packets[^1].Clone()); return this; }

        public byte[] Bytes() => _packets.SelectMany(p => p).ToArray();
    }

    private static TransportScanner Scan(byte[] bytes, int chunk = 1 << 20)
    {
        var scanner = new TransportScanner();
        for (var i = 0; i < bytes.Length; i += chunk) scanner.Feed(bytes.AsSpan(i, Math.Min(chunk, bytes.Length - i)));
        return scanner;
    }

    [Fact]
    public void CleanStreamHasNoErrorsAndTracksTime()
    {
        var s = Scan(new Stream().Tables().Play(10).Bytes());
        Assert.True(s.Recognized);
        Assert.Equal(0, s.TeiTotal + s.ContinuityTotal + s.SyncLossTotal);
        Assert.Empty(s.Gaps);
        Assert.InRange(s.Position, 9.9, 10.1);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => (long)i), s.Seconds.Keys.Where(k => k < 10));
    }

    [Fact]
    public void OddChunkBoundariesGiveIdenticalResults()
    {
        var bytes = new Stream().Tables().Play(3).Skip(Audio).Data().Play(2).Bytes();
        var whole = Scan(bytes);
        foreach (var chunk in new[] { 1, 7, 187, 189, 4096 })
        {
            var parts = Scan(bytes, chunk);
            Assert.Equal(whole.ContinuityTotal, parts.ContinuityTotal);
            Assert.Equal(whole.PacketCount, parts.PacketCount);
            Assert.Equal(whole.Position, parts.Position, 6);
        }
    }

    [Fact]
    public void LostPacketIsACountedContinuityJumpInItsSecond()
    {
        var s = Scan(new Stream().Tables().Play(3.02).Skip(Audio).Data().Play(1).Bytes());
        Assert.Equal(1, s.ContinuityTotal);
        Assert.Equal(1, s.Seconds[3].Continuity);
    }

    [Fact]
    public void FlaggedPacketsCountAsUncorrectable()
    {
        var s = Scan(new Stream().Tables().Play(1).Data(count: 1).Last(p => p[1] |= 0x80).Data().Bytes());
        Assert.Equal(1, s.TeiTotal);
    }

    [Fact]
    public void SingleDuplicatePacketIsAllowed()
    {
        var once = Scan(new Stream().Tables().Play(1).Data(count: 1).Repeat().Data().Bytes());
        Assert.Equal(0, once.ContinuityTotal);
        var twice = Scan(new Stream().Tables().Play(1).Data(count: 1).Repeat().Repeat().Data().Bytes());
        Assert.Equal(1, twice.ContinuityTotal);
    }

    [Fact]
    public void AnnouncedDiscontinuityIsNotAnError()
    {
        var s = Scan(new Stream().Tables().Play(1).Skip(Video).Clock(0.04, discontinuity: true).Data().Play(1).Bytes());
        Assert.Equal(0, s.ContinuityTotal);
        Assert.Equal(1, s.ClockResets);
    }

    [Fact]
    public void ClockJumpIsRecordedAsSuspectedMissingTime()
    {
        var s = Scan(new Stream().Tables().Play(5).Clock(102).Data().Play(2).Bytes());
        var gap = Assert.Single(s.Gaps);
        Assert.Equal(4, gap.Second);
        Assert.Equal(102.0, gap.Seconds, 1);
        Assert.InRange(s.Position, 108.9, 109.1);
    }

    [Fact]
    public void ClockWrapIsNotAGap()
    {
        var stream = new Stream { Pcr = (1L << 33) * 300 - 27_000_000 }; // one second before wrap
        var s = Scan(stream.Tables().Play(3).Bytes());
        Assert.Empty(s.Gaps);
        Assert.Equal(0, s.ClockResets);
        Assert.InRange(s.Position, 2.9, 3.1);
    }

    [Fact]
    public void GarbageCausesOneSyncLossThenRecovers()
    {
        var junk = new byte[100];
        var s = Scan(new Stream().Tables().Play(1).Raw(junk).Play(1).Bytes());
        Assert.Equal(1, s.SyncLossTotal);
        Assert.Equal(0, s.ContinuityTotal);
        Assert.InRange(s.Position, 1.9, 2.1);
    }

    [Fact]
    public void NonTransportDataIsNotRecognized()
    {
        var random = new byte[188 * 50];
        new Random(4).NextBytes(random);
        for (var i = 0; i < random.Length; i++) if (random[i] == 0x47) random[i] = 0;
        Assert.False(Scan(random).Recognized);
    }

    private static (string Db, Func<SqliteConnection> Open) Database()
    {
        var file = Path.Combine(Path.GetTempPath(), "rh-" + Guid.NewGuid().ToString("N") + ".db");
        SqliteConnection Open()
        {
            var db = new SqliteConnection("Data Source=" + file + ";Foreign Keys=True;Pooling=False");
            db.Open();
            Schema.Ensure(db);
            return db;
        }

        using (var db = Open())
        {
            Schema.Exec(db, "INSERT INTO captures(capture_id,timer_id,path,started_at,status) VALUES(7,'t','/x.ts','2026-01-01T00:00:00+00:00','recording')");
        }

        return (file, Open);
    }

    private static long Count(Func<SqliteConnection> open, string sql)
    {
        using var db = open();
        return Schema.Scalar(db, sql);
    }

    [Fact]
    public async Task FollowsAGrowingFileAndKeepsEvidenceAfterItIsDeleted()
    {
        var (dbFile, open) = Database();
        var media = Path.GetTempFileName();
        var bytes = new Stream().Tables().Play(4).Skip(Audio).Data().Play(3).Clock(30).Data().Play(2).Bytes();
        var recording = true;
        var worker = new TransportWorker(7, media, open, () => Volatile.Read(ref recording), TimeSpan.FromMilliseconds(5));
        var scan = worker.RunAsync(CancellationToken.None);
        // Append in uneven pieces like the DVR does, then delete the file before the scan ends.
        for (var i = 0; i < bytes.Length; i += 5000)
        {
            using (var f = new FileStream(media, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                f.Write(bytes, i, Math.Min(5000, bytes.Length - i));
            await Task.Delay(2);
        }

        File.Delete(media);
        Volatile.Write(ref recording, false);
        Assert.Equal("complete", await scan);
        Assert.Equal(1, Count(open, "SELECT continuity FROM transport WHERE capture_id=7 AND state='complete' AND live=1"));
        // Media time starts at the first clock reference, so 100 clock packets 40 ms apart end at 3.96 s.
        Assert.Equal(3, Count(open, "SELECT coalesce(max(t), -1) FROM transport_seconds WHERE capture_id=7 AND continuity=1"));
        Assert.Equal(1, Count(open, "SELECT count(*) FROM transport_gaps WHERE capture_id=7 AND seconds BETWEEN 29.9 AND 30.1"));
        Assert.Equal(bytes.Length, Count(open, "SELECT bytes FROM transport WHERE capture_id=7"));
        File.Delete(dbFile);
    }

    [Fact]
    public async Task ConvertedOrForeignFilesAreMarkedUnsupported()
    {
        var (dbFile, open) = Database();
        var media = Path.GetTempFileName();
        var random = new byte[6 * 1024 * 1024];
        new Random(2).NextBytes(random);
        File.WriteAllBytes(media, random);
        Assert.Equal("unsupported", await new TransportWorker(7, media, open, () => false).RunAsync(CancellationToken.None));
        Assert.Equal(1, Count(open, "SELECT count(*) FROM transport WHERE state='unsupported'"));
        File.Delete(media);
        File.Delete(dbFile);
    }

    [Fact]
    public async Task RescanReplacesEarlierPartialResults()
    {
        var (dbFile, open) = Database();
        var media = Path.GetTempFileName();
        File.WriteAllBytes(media, new Stream().Tables().Play(2).Skip(Audio).Data().Play(1).Bytes());
        await new TransportWorker(7, media, open, () => false).RunAsync(CancellationToken.None);
        await new TransportWorker(7, media, open, () => false) { Live = false }.RunAsync(CancellationToken.None);
        Assert.Equal(1, Count(open, "SELECT count(*) FROM transport_seconds"));
        Assert.Equal(0, Count(open, "SELECT live FROM transport"));
        File.Delete(media);
        File.Delete(dbFile);
    }
}
