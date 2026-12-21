using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RecordingHealth;

// Full-decode analysis after each DVR recording finishes: a durable, one-at-a-time queue.
internal sealed partial class DvrMonitor
{
    private const int MaxAttempts = 3;
    private const int DecodeThreads = 2;

    private readonly object _decodeLock = new();
    private Task? _decode;
    private CancellationTokenSource? _decodeCancel;
    private string? _decodeItem;

    /// <summary>Stops and forgets any analysis for a library item (deleted or removed recordings).</summary>
    public void CancelAnalysis(string itemId)
    {
        lock (_decodeLock)
        {
            if (_decodeItem == itemId) _decodeCancel?.Cancel();
        }

        using var db = Db();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM jobs WHERE item_id=$id";
        cmd.Parameters.AddWithValue("$id", itemId);
        cmd.ExecuteNonQuery();
    }

    // Queue every linked DVR recording that has no decode result yet (new ones and missed ones).
    private void QueueAnalysis(DateTime now)
    {
        using var db = Db();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO jobs(item_id, path, size, kind, priority, status, created_at, updated_at)
            SELECT r.item_id, r.path, r.size, 'decode', CAST(strftime('%s', c.started_at) AS INTEGER), 'queued', $now, $now
            FROM captures c JOIN recordings r ON r.item_id = c.item_id
            WHERE c.status <> 'recording'
              AND NOT EXISTS (SELECT 1 FROM scans s WHERE s.item_id = r.item_id AND s.kind = 'decode')
            ON CONFLICT(item_id, kind) DO NOTHING;
            UPDATE jobs SET status='queued', updated_at=$now WHERE status='running' AND $idle = 1;
            """;
        cmd.Parameters.AddWithValue("$now", Iso(now));
        // A 'running' job with no worker was interrupted by a restart; queue it again.
        lock (_decodeLock) cmd.Parameters.AddWithValue("$idle", _decode is null || _decode.IsCompleted ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    private void RunAnalysis(CancellationToken stoppingToken)
    {
        lock (_decodeLock)
        {
            if (_decode is { IsCompleted: false }) return;
        }

        // Defer heavy decoding while anyone is watching; packet evidence is already saved live.
        if (sessions.Sessions.Any(s => s.NowPlayingItem is not null)) return;
        if (string.IsNullOrEmpty(encoder.EncoderPath)) return;

        (long Id, string Item, string Path, long Size)? job = null;
        double? expected = null;
        using (var db = Db())
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT j.job_id, j.item_id, j.path, j.size, t.position
                FROM jobs j LEFT JOIN captures c ON c.item_id = j.item_id LEFT JOIN transport t USING(capture_id)
                WHERE j.status = 'queued' ORDER BY j.priority DESC, j.job_id LIMIT 1
                """;
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                job = (r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3));
                expected = r.IsDBNull(4) ? null : r.GetDouble(4);
            }
        }

        if (job is not { } j) return;
        if (!File.Exists(j.Path) || new FileInfo(j.Path).Length != j.Size)
        {
            Finish(j.Id, "failed", "file changed or missing");
            return;
        }

        UpdateJob(j.Id, "UPDATE jobs SET status='running', attempts=attempts+1, updated_at=$now WHERE job_id=$job");
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        lock (_decodeLock)
        {
            _decodeCancel = cancel;
            _decodeItem = j.Item;
            _decode = Task.Run(() => Decode(j.Id, j.Item, j.Path, expected, cancel, stoppingToken), CancellationToken.None);
        }
    }

    private async Task Decode(long job, string item, string path, double? expected, CancellationTokenSource cancel, CancellationToken stopping)
    {
        try
        {
            logger.LogInformation("Recording Health analyzing {Path}", path);
            var (metrics, damage) = await DecodeRunner.Analyze(encoder.EncoderPath, path, DecodeThreads, expected, cancel.Token).ConfigureAwait(false);
            Store(job, item, metrics, damage);
            logger.LogInformation("Recording Health analysis finished for {Path}", path);
        }
        catch (OperationCanceledException)
        {
            // Shutdown leaves the job queued; deletion already removed it.
            if (stopping.IsCancellationRequested) UpdateJob(job, "UPDATE jobs SET status='queued', attempts=attempts-1, updated_at=$now WHERE job_id=$job");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or SqliteException)
        {
            logger.LogWarning(ex, "Recording Health analysis failed for {Path}", path);
            UpdateJob(job, "UPDATE jobs SET status=CASE WHEN attempts >= " + MaxAttempts + " THEN 'failed' ELSE 'queued' END, error=$error, updated_at=$now WHERE job_id=$job",
                ("$error", ex.Message));
        }
        finally
        {
            lock (_decodeLock)
            {
                _decodeItem = null;
                _decodeCancel = null;
            }

            cancel.Dispose();
        }
    }

    // Results replace any earlier decode for the item, in the imported scans' format.
    private void Store(long job, string item, Dictionary<string, object?> metrics, List<long[]> damage)
    {
        using var db = Db();
        using var tx = db.BeginTransaction();
        void Exec(string sql, params (string Name, object Value)[] args)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$item", item);
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
            cmd.ExecuteNonQuery();
        }

        // The job may have been cancelled by a deletion while decoding.
        using (var check = db.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT count(*) FROM jobs j JOIN recordings r ON r.item_id = j.item_id WHERE j.job_id=$job";
            check.Parameters.AddWithValue("$job", job);
            if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) == 0) return;
        }

        Exec("DELETE FROM damage WHERE item_id=$item");
        Exec("INSERT INTO scans VALUES($item, 'decode', $metrics) ON CONFLICT(item_id, kind) DO UPDATE SET metrics=excluded.metrics",
            ("$metrics", JsonSerializer.Serialize(metrics)));
        foreach (var d in damage)
        {
            Exec("INSERT INTO damage VALUES($item, $s, $b, $v, $a, $w)", ("$s", d[0]), ("$b", d[1]), ("$v", d[2]), ("$a", d[3]), ("$w", d[4]));
        }

        Exec("UPDATE jobs SET status='done', error=NULL, updated_at=$now WHERE job_id=$job", ("$job", job), ("$now", Iso(DateTime.UtcNow)));
        tx.Commit();
    }

    private void Finish(long job, string status, string error) =>
        UpdateJob(job, "UPDATE jobs SET status=$status, error=$error, updated_at=$now WHERE job_id=$job", ("$status", status), ("$error", error));

    private void UpdateJob(long job, string sql, params (string Name, object Value)[] args)
    {
        using var db = Db();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$job", job);
        cmd.Parameters.AddWithValue("$now", Iso(DateTime.UtcNow));
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }
}
