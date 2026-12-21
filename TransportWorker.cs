using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.RecordingHealth;

/// <summary>
/// Reads one recording file from the start while the DVR may still be writing it, and stores
/// packet evidence as it goes, so it is preserved even if a post-processor later rewrites the file.
/// </summary>
public sealed class TransportWorker
{
    public const int Parser = 1;
    private const int ChunkSize = 512 * 1024;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(5);

    private readonly long _captureId;
    private readonly string _path;
    private readonly Func<SqliteConnection> _open;
    private readonly Func<bool> _recording;
    private readonly TimeSpan _idle;

    /// <param name="recording">True while the DVR may still append to the file.</param>
    /// <param name="idle">Wait between reads once caught up with the writer.</param>
    public TransportWorker(long captureId, string path, Func<SqliteConnection> open, Func<bool> recording, TimeSpan? idle = null)
    {
        _captureId = captureId;
        _path = path;
        _open = open;
        _recording = recording;
        _idle = idle ?? TimeSpan.FromSeconds(1);
    }

    public bool Live { get; init; } = true;

    public async Task<string> RunAsync(CancellationToken ct)
    {
        var scanner = new TransportScanner();
        var flushedGaps = 0;
        Write(scanner, "scanning", ref flushedGaps, reset: true);
        try
        {
            // Delete sharing keeps the original inode readable if the file is renamed or unlinked.
            using var file = new FileStream(_path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 0,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            });
            var buffer = new byte[ChunkSize];
            var lastFlush = DateTime.UtcNow;
            var finalPass = false;
            while (true)
            {
                var read = await file.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read > 0)
                {
                    scanner.Feed(buffer.AsSpan(0, read));
                    if (scanner.Bytes >= 4 * 1024 * 1024 && !scanner.Recognized)
                    {
                        Write(scanner, "unsupported", ref flushedGaps);
                        return "unsupported";
                    }
                }
                else if (finalPass)
                {
                    break;
                }
                else if (_recording())
                {
                    await Task.Delay(_idle, ct).ConfigureAwait(false);
                }
                else
                {
                    // The DVR has finished: read whatever it flushed last, then stop at end of file.
                    finalPass = true;
                }

                if (DateTime.UtcNow - lastFlush >= FlushInterval)
                {
                    lastFlush = DateTime.UtcNow;
                    Write(scanner, "scanning", ref flushedGaps, settledOnly: true);
                }
            }

            var state = scanner.Recognized ? "complete" : "unsupported";
            Write(scanner, state, ref flushedGaps);
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Write(scanner, "failed", ref flushedGaps);
            return "failed";
        }
    }

    // Persist totals and every second that can no longer change. The writer's current second is
    // still filling, so it is held back until the final write.
    private void Write(TransportScanner scanner, string state, ref int flushedGaps, bool reset = false, bool settledOnly = false)
    {
        using var db = _open();
        using var tx = db.BeginTransaction();
        void Exec(string sql, params (string Name, object Value)[] args)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$id", _captureId);
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
            cmd.ExecuteNonQuery();
        }

        if (reset)
        {
            Exec("DELETE FROM transport_seconds WHERE capture_id=$id");
            Exec("DELETE FROM transport_gaps WHERE capture_id=$id");
        }

        var limit = settledOnly ? (long)Math.Floor(scanner.Position) - 1 : long.MaxValue;
        foreach (var (t, second) in scanner.Seconds.Where(s => s.Key < limit).ToList())
        {
            if (second.Tei + second.Continuity + second.SyncLosses > 0)
            {
                Exec("INSERT OR REPLACE INTO transport_seconds VALUES($id, $t, $tei, $cc, $sync)",
                    ("$t", t), ("$tei", second.Tei), ("$cc", second.Continuity), ("$sync", second.SyncLosses));
            }

            scanner.Seconds.Remove(t);
        }

        foreach (var gap in scanner.Gaps.Skip(flushedGaps))
        {
            Exec("INSERT OR REPLACE INTO transport_gaps VALUES($id, $t, $s)", ("$t", gap.Second), ("$s", gap.Seconds));
        }

        flushedGaps = scanner.Gaps.Count;
        Exec("""
            INSERT INTO transport VALUES($id, $state, $live, $bytes, $packets, $tei, $cc, $sync, $resets, $gaps, $pos, $parser, $now)
            ON CONFLICT(capture_id) DO UPDATE SET state=excluded.state, live=excluded.live, bytes=excluded.bytes,
              packets=excluded.packets, tei=excluded.tei, continuity=excluded.continuity, sync_losses=excluded.sync_losses,
              clock_resets=excluded.clock_resets, gap_seconds=excluded.gap_seconds, position=excluded.position,
              parser=excluded.parser, updated_at=excluded.updated_at
            """,
            ("$state", state), ("$live", Live ? 1 : 0), ("$bytes", scanner.Bytes), ("$packets", scanner.PacketCount),
            ("$tei", scanner.TeiTotal), ("$cc", scanner.ContinuityTotal), ("$sync", scanner.SyncLossTotal),
            ("$resets", scanner.ClockResets), ("$gaps", scanner.Gaps.Sum(g => g.Seconds)), ("$pos", scanner.Position),
            ("$parser", Parser),
            ("$now", DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture)));
        tx.Commit();
    }
}
