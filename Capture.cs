using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.RecordingHealth;

// Jellyfin-independent pieces of signal capture, so they can be unit tested.

/// <summary>Plugin database schema and upgrades.</summary>
public static class Schema
{
    public const int Version = 5;

    /// <summary>SQL for the scheduled end less a 90 s tolerance, in the stored timestamp format.</summary>
    public const string ScheduledEndGrace = "strftime('%Y-%m-%dT%H:%M:%S+00:00', scheduled_end, '-90 seconds')";

    private const string V1 = """
        CREATE TABLE IF NOT EXISTS recordings(
          item_id TEXT PRIMARY KEY,
          path TEXT NOT NULL UNIQUE,
          size INTEGER NOT NULL CHECK(size >= 0),
          recorded_at TEXT,
          date_source TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS by_recording_date ON recordings(recorded_at DESC);
        CREATE TABLE IF NOT EXISTS scans(
          item_id TEXT NOT NULL REFERENCES recordings ON DELETE CASCADE,
          kind TEXT NOT NULL CHECK(kind IN ('decode','transport')),
          metrics TEXT NOT NULL CHECK(json_valid(metrics)),
          PRIMARY KEY(item_id, kind)
        );
        CREATE TABLE IF NOT EXISTS damage(
          item_id TEXT NOT NULL REFERENCES recordings ON DELETE CASCADE,
          second INTEGER NOT NULL,
          blocks INTEGER NOT NULL,
          video INTEGER NOT NULL,
          audio INTEGER NOT NULL,
          warnings INTEGER NOT NULL,
          PRIMARY KEY(item_id, second)
        );
        """;

    // One row per DVR file attempt; samples are one per second of capture time.
    private const string V2 = """
        CREATE TABLE captures(
          capture_id INTEGER PRIMARY KEY,
          timer_id TEXT NOT NULL,
          path TEXT NOT NULL,
          title TEXT,
          channel TEXT,
          channel_name TEXT,
          scheduled_start TEXT,
          scheduled_end TEXT,
          started_at TEXT NOT NULL,
          ended_at TEXT,
          status TEXT NOT NULL CHECK(status IN ('recording','completed','interrupted')),
          item_id TEXT,
          size INTEGER,
          tuner TEXT,
          UNIQUE(timer_id, path)
        );
        CREATE INDEX captures_by_path ON captures(path);
        CREATE INDEX captures_by_start ON captures(started_at DESC);
        CREATE TABLE samples(
          capture_id INTEGER NOT NULL REFERENCES captures ON DELETE CASCADE,
          t INTEGER NOT NULL,
          strength REAL, quality REAL, symbol REAL, rate REAL,
          state INTEGER NOT NULL CHECK(state BETWEEN 0 AND 3),
          tuner TEXT,
          PRIMARY KEY(capture_id, t)
        ) WITHOUT ROWID;
        """;

    // Packet-level evidence read from the recording file while the DVR writes it. Seconds are on
    // the broadcast clock from the start of the file; only seconds with problems are stored.
    private const string V3 = """
        CREATE TABLE transport(
          capture_id INTEGER PRIMARY KEY REFERENCES captures ON DELETE CASCADE,
          state TEXT NOT NULL CHECK(state IN ('scanning','complete','unsupported','failed')),
          live INTEGER NOT NULL,
          bytes INTEGER NOT NULL, packets INTEGER NOT NULL,
          tei INTEGER NOT NULL, continuity INTEGER NOT NULL, sync_losses INTEGER NOT NULL,
          clock_resets INTEGER NOT NULL, gap_seconds REAL NOT NULL, position REAL NOT NULL,
          parser INTEGER NOT NULL, updated_at TEXT NOT NULL
        );
        CREATE TABLE transport_seconds(
          capture_id INTEGER NOT NULL REFERENCES captures ON DELETE CASCADE,
          t INTEGER NOT NULL,
          tei INTEGER NOT NULL, continuity INTEGER NOT NULL, sync_losses INTEGER NOT NULL,
          PRIMARY KEY(capture_id, t)
        ) WITHOUT ROWID;
        CREATE TABLE transport_gaps(
          capture_id INTEGER NOT NULL REFERENCES captures ON DELETE CASCADE,
          t INTEGER NOT NULL, seconds REAL NOT NULL,
          PRIMARY KEY(capture_id, t)
        ) WITHOUT ROWID;
        """;

    // Durable analysis queue: one decode job per library item, newest recordings first.
    private const string V4 = """
        CREATE TABLE jobs(
          job_id INTEGER PRIMARY KEY,
          item_id TEXT NOT NULL,
          path TEXT NOT NULL,
          size INTEGER NOT NULL,
          kind TEXT NOT NULL CHECK(kind IN ('decode')),
          priority INTEGER NOT NULL,
          status TEXT NOT NULL CHECK(status IN ('queued','running','done','failed','cancelled')),
          attempts INTEGER NOT NULL DEFAULT 0,
          error TEXT,
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL,
          UNIQUE(item_id, kind)
        );
        CREATE INDEX jobs_by_priority ON jobs(status, priority DESC);
        """;

    // Correct captures that ran to their scheduled end but were marked interrupted (plugin 0.3).
    private const string V5 = "UPDATE captures SET status='completed' WHERE status='interrupted' AND ended_at >= " + ScheduledEndGrace + ";";

    /// <summary>Create or upgrade the schema. Safe to call on every open.</summary>
    public static void Ensure(SqliteConnection db)
    {
        var version = Scalar(db, "PRAGMA user_version");
        if (version >= Version) return;
        using var tx = db.BeginTransaction();
        if (version < 1) Exec(db, V1, tx);
        if (version < 2) Exec(db, V2, tx);
        if (version < 3) Exec(db, V3, tx);
        if (version < 4) Exec(db, V4, tx);
        if (version < 5) Exec(db, V5, tx);
        Exec(db, "PRAGMA user_version=" + Version.ToString(CultureInfo.InvariantCulture), tx);
        tx.Commit();
        // WAL lets the dashboard read while the collector writes.
        Exec(db, "PRAGMA journal_mode=WAL");
    }

    public static long Scalar(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public static void Exec(SqliteConnection db, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

/// <summary>One tuner entry from an HDHomeRun status.json.</summary>
public sealed record TunerReading(string Resource, string? Channel, double? Strength,
    double? Quality, double? Symbol, double? Rate);

/// <summary>Sample attribution states stored in the samples table.</summary>
public enum SampleState
{
    Attributed = 0,
    NoMatch = 1,
    Ambiguous = 2,
    Unreachable = 3
}

public sealed record SampleResult(SampleState State, TunerReading? Reading);

public static class SampleMatcher
{
    /// <summary>Parse status.json, ignoring malformed entries.</summary>
    public static List<TunerReading> Parse(byte[] json)
    {
        var list = new List<TunerReading>();
        if (JsonNode.Parse(json) is not JsonArray array) throw new FormatException("status.json is not an array");
        foreach (var node in array)
        {
            if (node is not JsonObject o || Str(o, "Resource") is not string resource) continue;
            list.Add(new TunerReading(resource, Str(o, "VctNumber"), Num(o, "SignalStrengthPercent"),
                Num(o, "SignalQualityPercent"), Num(o, "SymbolQualityPercent"), Num(o, "NetworkRate")));
        }

        return list;
    }

    /// <summary>
    /// Attribute a reading to a capture only when exactly one tuner across all devices is on
    /// its channel and no other active capture shares that channel. Anything else is
    /// stored as uncertain instead of guessed.
    /// </summary>
    public static SampleResult Match(string? channel, IReadOnlyList<TunerReading> readings,
        int capturesOnChannel, bool anyDeviceUnreachable)
    {
        if (string.IsNullOrEmpty(channel)) return new(SampleState.NoMatch, null);
        var matches = readings.Where(r => string.Equals(r.Channel, channel, StringComparison.Ordinal)).ToList();
        if (matches.Count == 1 && capturesOnChannel == 1) return new(SampleState.Attributed, matches[0]);
        if (matches.Count > 1 || (matches.Count == 1 && capturesOnChannel > 1)) return new(SampleState.Ambiguous, null);
        return new(anyDeviceUnreachable ? SampleState.Unreachable : SampleState.NoMatch, null);
    }

    private static string? Str(JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var n) && n is not null && n.ToString() is { Length: > 0 } s ? s : null;

    private static double? Num(JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var n) && n is not null
        && double.TryParse(n.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
        && double.IsFinite(v) ? v : null;
}

/// <summary>File birth time. .NET reports ctime/mtime on Linux, so ask the kernel via statx.</summary>
public static partial class BirthTime
{
    private const int AtFdCwd = -100;
    private const uint StatxBtime = 0x800;

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(int dirfd, string path, int flags, uint mask, byte[] buffer);

    /// <summary>UTC creation time, or null when the platform or filesystem does not record it.</summary>
    public static DateTime? Get(string path)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            var buffer = new byte[256];
            if (Statx(AtFdCwd, path, 0, StatxBtime, buffer) != 0) return null;
            // struct statx: stx_mask at 0, stx_btime {s64 tv_sec; u32 tv_nsec} at 80.
            if ((BinaryPrimitives.ReadUInt32LittleEndian(buffer) & StatxBtime) == 0) return null;
            var seconds = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(80));
            var nanos = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(88));
            return DateTime.UnixEpoch.AddSeconds(seconds).AddTicks(nanos / 100);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}
