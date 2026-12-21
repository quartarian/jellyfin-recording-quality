using System.Text;
using Jellyfin.Plugin.RecordingHealth;
using Microsoft.Data.Sqlite;
using Xunit;

public class CaptureTests
{
    // Captured from an HDHomeRun CONNECT DUO with one tuner streaming.
    private const string Status = """
        [{"Resource":"tuner0","VctNumber":"3.1","VctName":"WKYC-HD","Frequency":503000000,"SignalStrengthPercent":100,
          "SignalQualityPercent":91,"SymbolQualityPercent":100,"TargetIP":"192.168.1.168","NetworkRate":3498528},
         {"Resource":"tuner1"}]
        """;

    private static List<TunerReading> Readings(string json = Status) => SampleMatcher.Parse(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void ParsesActiveAndIdleTuners()
    {
        var r = Readings();
        Assert.Equal(2, r.Count);
        Assert.Equal(new TunerReading("tuner0", "3.1", 100, 91, 100, 3498528), r[0]);
        Assert.Null(r[1].Channel);
    }

    [Fact]
    public void AttributesOnlyAnUnambiguousTuner()
    {
        var r = Readings();
        Assert.Equal(SampleState.Attributed, SampleMatcher.Match("3.1", r, 1, false).State);
        Assert.Equal("tuner0", SampleMatcher.Match("3.1", r, 1, false).Reading!.Resource);
        Assert.Equal(SampleState.Ambiguous, SampleMatcher.Match("3.1", r, 2, false).State);
        Assert.Equal(SampleState.NoMatch, SampleMatcher.Match("5.1", r, 1, false).State);
        Assert.Equal(SampleState.Unreachable, SampleMatcher.Match("5.1", r, 1, true).State);
        Assert.Equal(SampleState.NoMatch, SampleMatcher.Match(null, r, 1, false).State);
    }

    [Fact]
    public void TwoTunersOnOneChannelAreAmbiguous()
    {
        var r = Readings("""[{"Resource":"tuner0","VctNumber":"3.1"},{"Resource":"tuner1","VctNumber":"3.1"}]""");
        Assert.Equal(SampleState.Ambiguous, SampleMatcher.Match("3.1", r, 1, false).State);
    }

    [Fact]
    public void RejectsNonArrayStatus() =>
        Assert.Throws<FormatException>(() => Readings("""{"Resource":"tuner0"}"""));

    [Fact]
    public void UpgradesVersionOneDatabaseAndCascadesDeletes()
    {
        using var db = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        db.Open();
        Schema.Exec(db, """
            CREATE TABLE recordings(item_id TEXT PRIMARY KEY, path TEXT NOT NULL UNIQUE, size INTEGER NOT NULL, recorded_at TEXT, date_source TEXT NOT NULL);
            INSERT INTO recordings VALUES('a','/media/a.ts',1,'2026-01-01T00:00:00+00:00','created');
            PRAGMA user_version=1;
            """);
        Schema.Ensure(db);
        Schema.Ensure(db);
        Assert.Equal(Schema.Version, Schema.Scalar(db, "PRAGMA user_version"));
        Assert.Equal(1, Schema.Scalar(db, "SELECT count(*) FROM recordings"));
        Schema.Exec(db, """
            INSERT INTO captures(capture_id,timer_id,path,started_at,status) VALUES(1,'t','/media/b.ts','2026-01-01T00:00:00+00:00','recording');
            INSERT INTO samples VALUES(1,0,90,80,100,1,0,'tuner0'),(1,1,NULL,NULL,NULL,NULL,2,NULL);
            INSERT INTO transport VALUES(1,'complete',1,10,1,0,0,0,0,0,1,1,'2026-01-01T00:00:00+00:00');
            INSERT INTO transport_seconds VALUES(1,5,0,2,0);
            INSERT INTO transport_gaps VALUES(1,9,102.5);
            DELETE FROM captures;
            """);
        foreach (var table in new[] { "samples", "transport", "transport_seconds", "transport_gaps" })
            Assert.Equal(0, Schema.Scalar(db, "SELECT count(*) FROM " + table));
    }

    [Fact]
    public void ReadsFileBirthTime()
    {
        var file = Path.GetTempFileName();
        try
        {
            var before = DateTime.UtcNow.AddSeconds(-5);
            File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var born = BirthTime.Get(file);
            Assert.NotNull(born); // Linux temp filesystems (ext4, btrfs, tmpfs) record birth times
            Assert.InRange(born.Value, before, DateTime.UtcNow.AddSeconds(1));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void UpgradeMarksCapturesThatReachedTheirScheduledEndCompleted()
    {
        using var db = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        db.Open();
        Schema.Ensure(db);
        Schema.Exec(db, """
            INSERT INTO captures(capture_id,timer_id,path,scheduled_end,started_at,ended_at,status) VALUES
              (1,'a','/a.ts','2026-12-21T08:30:00+00:00','2026-12-21T08:00:04+00:00','2026-12-21T08:29:57+00:00','interrupted'),
              (2,'b','/b.ts','2026-12-21T08:30:00+00:00','2026-12-21T08:00:04+00:00','2026-12-21T08:10:00+00:00','interrupted');
            PRAGMA user_version=4;
            """);
        Schema.Ensure(db);
        Assert.Equal(1, Schema.Scalar(db, "SELECT count(*) FROM captures WHERE capture_id=1 AND status='completed'"));
        Assert.Equal(1, Schema.Scalar(db, "SELECT count(*) FROM captures WHERE capture_id=2 AND status='interrupted'"));
    }
}
