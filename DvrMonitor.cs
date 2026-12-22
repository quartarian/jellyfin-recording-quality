using System.Globalization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RecordingHealth;

/// <summary>
/// Follows Jellyfin's DVR and stores one HDHomeRun reading per second for each active recording.
/// Read-only towards tuners and recordings: it only polls status.json and never opens streams.
/// </summary>
internal sealed partial class DvrMonitor(
    ILiveTvManager liveTv,
    IRecordingsManager recordings,
    ILibraryManager library,
    IServerConfigurationManager config,
    IApplicationPaths paths,
    MediaBrowser.Controller.Session.ISessionManager sessions,
    MediaBrowser.Controller.MediaEncoding.IMediaEncoder encoder,
    ILogger<DvrMonitor> logger) : BackgroundService
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromMilliseconds(900),
        MaxResponseContentBufferSize = 128 * 1024
    };

    private readonly Dictionary<string, Active> _active = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missingPath = new(StringComparer.Ordinal);

    private static string DvrId(TimerInfoDto timer) =>
        string.IsNullOrEmpty(timer.ExternalId) ? timer.Id : timer.ExternalId;
    private DateTime _lastTimers = DateTime.MinValue, _lastLink = DateTime.MinValue, _lastWarning = DateTime.MinValue;

    private sealed class Active
    {
        public long Id { get; init; }
        public required string TimerId { get; init; }
        public required string Path { get; init; }
        public string? Channel { get; init; }
        public DateTime Started { get; init; }
        public bool Recovered { get; set; }

        /// <summary>Last refresh that reported this recording as in progress.</summary>
        public DateTime LastSeen { get; set; }

        /// <summary>Cleared when the DVR has finished, so the packet scan drains to end of file.</summary>
        public volatile bool Recording = true;

        public Task? Scan { get; set; }

        /// <summary>Absent from the latest refresh; stop sampling but don't finish yet.</summary>
        public bool Missing { get; set; }
    }

    // A single failed or inconsistent timer poll must not end a capture.
    private static readonly TimeSpan FinishGrace = TimeSpan.FromSeconds(15);

    internal static string Iso(DateTime utc) =>
        utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Recording Health signal capture started");
        try
        {
            Recover();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Recording Health could not open its database; signal capture disabled");
            return;
        }

        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await tick.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                var now = DateTime.UtcNow;
                if (now - _lastTimers >= TimeSpan.FromSeconds(_active.Count > 0 ? 2 : 5))
                {
                    _lastTimers = now;
                    await RefreshTimers(now, stoppingToken).ConfigureAwait(false);
                }

                if (_active.Count > 0) await Sample(now, stoppingToken).ConfigureAwait(false);

                if (now - _lastLink >= TimeSpan.FromSeconds(30))
                {
                    _lastLink = now;
                    LinkFinished(now);
                    CatchUp(stoppingToken);
                    QueueAnalysis(now);
                    RunAnalysis(stoppingToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // Never let monitoring problems affect the DVR; log at most once a minute.
                if (DateTime.UtcNow - _lastWarning > TimeSpan.FromMinutes(1))
                {
                    _lastWarning = DateTime.UtcNow;
                    logger.LogWarning(ex, "Recording Health signal capture error");
                }
            }
        }
    }

    private SqliteConnection Db() => ReportStore.Open(paths, writable: true)!;

    private readonly HashSet<long> _scanning = new();
    private Task? _catchUp;

    // Read the recording's packets while the DVR writes it, so evidence survives post-processing.
    private Task StartScan(Active capture, CancellationToken stoppingToken)
    {
        lock (_scanning) _scanning.Add(capture.Id);
        var worker = new TransportWorker(capture.Id, capture.Path, Db, () => capture.Recording);
        return Task.Run(() => Scan(worker, capture.Id, capture.Path, stoppingToken), stoppingToken);
    }

    private async Task Scan(TransportWorker worker, long id, string path, CancellationToken ct)
    {
        try
        {
            var state = await worker.RunAsync(ct).ConfigureAwait(false);
            logger.LogInformation("Recording Health packet scan {State} for {Path}", state, path);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Recording Health packet scan failed for {Path}", path);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down: the row stays 'scanning' and the file is rescanned later.
        }
        finally
        {
            lock (_scanning) _scanning.Remove(id);
        }
    }

    // Scan finished captures that were missed or interrupted (e.g. by a restart), one at a time.
    private void CatchUp(CancellationToken ct)
    {
        if (_catchUp is { IsCompleted: false }) return;
        using var db = Db();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT c.capture_id, c.path FROM captures c LEFT JOIN transport t USING(capture_id)
            WHERE c.status <> 'recording' AND (t.state IS NULL OR t.state = 'scanning')
            ORDER BY c.started_at DESC
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var (id, path) = (r.GetInt64(0), r.GetString(1));
            lock (_scanning) if (_scanning.Contains(id)) continue;
            if (!File.Exists(path)) continue;
            lock (_scanning) _scanning.Add(id);
            var worker = new TransportWorker(id, path, Db, () => false) { Live = false };
            _catchUp = Task.Run(() => Scan(worker, id, path, ct), ct);
            return;
        }
    }

    // Reload captures left open by a restart; the next timer check closes stale ones.
    private void Recover()
    {
        using var db = Db();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT capture_id, timer_id, path, channel, started_at FROM captures WHERE status='recording'";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            _active[r.GetString(1) + "|" + r.GetString(2)] = new Active
            {
                Id = r.GetInt64(0), TimerId = r.GetString(1), Path = r.GetString(2),
                Channel = r.IsDBNull(3) ? null : r.GetString(3),
                Started = DateTime.Parse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
                Recovered = true,
                LastSeen = DateTime.UtcNow
            };
        }
    }

    private async Task RefreshTimers(DateTime now, CancellationToken ct)
    {
        var timers = (await liveTv.GetTimers(new TimerQuery(), ct).ConfigureAwait(false)).Items;
        var current = new HashSet<string>(StringComparer.Ordinal);
        foreach (var timer in timers.Where(t => t.Status == RecordingStatus.InProgress))
        {
            // TimerInfoDto.Id is a hashed API id; the DVR tracks recordings by the raw ExternalId.
            var timerId = DvrId(timer);
            if (recordings.GetActiveRecordingPath(timerId) is not string path)
            {
                if (_missingPath.Add(timerId)) logger.LogWarning("Recording Health could not find the file for in-progress timer {Timer}", timer.Name);
                continue;
            }

            var key = timerId + "|" + path;
            current.Add(key);
            if (_active.TryGetValue(key, out var known))
            {
                known.Recovered = false;
                known.LastSeen = now;
                known.Missing = false;
                known.Scan ??= StartScan(known, stoppingToken: ct);
                continue;
            }

            var started = Start(timer, path, now);
            started.LastSeen = now;
            started.Scan = StartScan(started, ct);
            _active[key] = started;
        }

        foreach (var (key, capture) in _active.Where(a => !current.Contains(a.Key)).ToList())
        {
            capture.Missing = true;
            if (now - capture.LastSeen < FinishGrace) continue;
            var timer = timers.FirstOrDefault(t => DvrId(t) == capture.TimerId);
            // The recording ended when it was last seen in progress, not when the grace period expired.
            Finish(capture, timer?.Status == RecordingStatus.Completed && !capture.Recovered, capture.LastSeen);
            capture.Recording = false;
            _active.Remove(key);
        }
    }

    private Active Start(TimerInfoDto timer, string path, DateTime now)
    {
        string? number = null, name = timer.ChannelName;
        if (timer.ChannelId != Guid.Empty && library.GetItemById(timer.ChannelId) is LiveTvChannel channel)
        {
            number = channel.Number;
            name ??= channel.Name;
        }

        // The DVR creates the file at capture start. Use its birth time when plausible, so
        // timings stay exact even if Jellyfin or the plugin restarted mid-recording.
        var scheduled = timer.StartDate.ToUniversalTime().AddSeconds(-timer.PrePaddingSeconds);
        var started = now;
        if (BirthTime.Get(path) is DateTime created && created <= now && created >= scheduled.AddMinutes(-10))
        {
            started = created;
        }

        using var db = Db();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO captures(timer_id, path, title, channel, channel_name, scheduled_start, scheduled_end, started_at, status)
            VALUES($timer, $path, $title, $channel, $name, $start, $end, $started, 'recording')
            ON CONFLICT(timer_id, path) DO UPDATE SET status='recording', ended_at=NULL
            RETURNING capture_id, started_at
            """;
        cmd.Parameters.AddWithValue("$timer", DvrId(timer));
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$title", (object?)timer.Name ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$channel", (object?)number ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$name", (object?)name ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$start", Iso(scheduled));
        cmd.Parameters.AddWithValue("$end", Iso(timer.EndDate.ToUniversalTime().AddSeconds(timer.PostPaddingSeconds)));
        cmd.Parameters.AddWithValue("$started", Iso(started));
        using var r = cmd.ExecuteReader();
        r.Read();
        logger.LogInformation("Recording Health capturing signal for {Title} on channel {Channel}", timer.Name, number);
        return new Active
        {
            Id = r.GetInt64(0), TimerId = DvrId(timer), Path = path, Channel = number,
            Started = DateTime.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)
        };
    }

    private void Finish(Active capture, bool completed, DateTime now)
    {
        using var db = Db();
        using var cmd = db.CreateCommand();
        // A capture recovered after downtime ends at its last reading, not at discovery time.
        cmd.CommandText = capture.Recovered
            ? "UPDATE captures SET status='interrupted', ended_at=coalesce(strftime('%Y-%m-%dT%H:%M:%S+00:00', started_at, '+' || ((SELECT max(t) FROM samples WHERE capture_id=$id) + 1) || ' seconds'), $now) WHERE capture_id=$id"
            // Jellyfin drops completed timers from its list, so a recording that ran to its
            // scheduled end counts as completed even when its timer can no longer be found.
            : "UPDATE captures SET ended_at=$now, status=CASE WHEN $status='completed' OR $now >= " + Schema.ScheduledEndGrace + " THEN 'completed' ELSE 'interrupted' END WHERE capture_id=$id";
        cmd.Parameters.AddWithValue("$id", capture.Id);
        cmd.Parameters.AddWithValue("$now", Iso(now));
        cmd.Parameters.AddWithValue("$status", completed ? "completed" : "interrupted");
        cmd.ExecuteNonQuery();
    }

    private async Task Sample(DateTime now, CancellationToken ct)
    {
        var sampling = _active.Values.Where(a => !a.Missing).ToList();
        if (sampling.Count == 0) return;
        var hosts = (config.GetConfiguration("livetv") as LiveTvOptions)?.TunerHosts?
            .Where(h => string.Equals(h.Type, "hdhomerun", StringComparison.OrdinalIgnoreCase))
            .Select(h => h.Url).ToList() ?? [];
        var polls = await Task.WhenAll(hosts.Select(h => Poll(h, ct))).ConfigureAwait(false);
        var readings = polls.Where(p => p is not null).SelectMany(p => p!).ToList();
        var unreachable = polls.Any(p => p is null);
        var perChannel = sampling.GroupBy(a => a.Channel ?? string.Empty).ToDictionary(g => g.Key, g => g.Count());

        using var db = Db();
        using var tx = db.BeginTransaction();
        foreach (var capture in sampling)
        {
            var t = (long)Math.Floor((now - capture.Started).TotalSeconds);
            if (t < 0) continue;
            var result = SampleMatcher.Match(capture.Channel, readings,
                perChannel.GetValueOrDefault(capture.Channel ?? string.Empty), unreachable);
            var reading = result.Reading;
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO samples VALUES($id, $t, $strength, $quality, $symbol, $rate, $state, $tuner);
                UPDATE captures SET tuner=coalesce(tuner, $tuner) WHERE capture_id=$id AND $state=0;
                """;
            cmd.Parameters.AddWithValue("$id", capture.Id);
            cmd.Parameters.AddWithValue("$t", t);
            cmd.Parameters.AddWithValue("$strength", (object?)reading?.Strength ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$quality", (object?)reading?.Quality ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$symbol", (object?)reading?.Symbol ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rate", (object?)reading?.Rate ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$state", (int)result.State);
            cmd.Parameters.AddWithValue("$tuner", (object?)reading?.Resource ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static async Task<List<TunerReading>?> Poll(string? url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        try
        {
            var status = new UriBuilder(uri) { Path = "/status.json", Query = string.Empty, Fragment = string.Empty }.Uri;
            return SampleMatcher.Parse(await Http.GetByteArrayAsync(status, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException
            or System.Text.Json.JsonException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    // Attach finished captures to their library item and give the report an exact recording date.
    private void LinkFinished(DateTime now)
    {
        using var db = Db();
        var pending = new List<(long Id, string Path, string Started)>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT capture_id, path, started_at FROM captures WHERE item_id IS NULL AND status <> 'recording' AND ended_at >= $since";
            cmd.Parameters.AddWithValue("$since", Iso(now.AddDays(-2)));
            using var r = cmd.ExecuteReader();
            while (r.Read()) pending.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        }

        foreach (var (id, path, started) in pending)
        {
            // FindByPath hides alternate versions. Link only the physical file's
            // own row, never its presentation group's primary or an ambiguous ID.
            var matches = library.GetItemList(new InternalItemsQuery
            {
                Path = path, IsFolder = false, Limit = 2, GroupByPresentationUniqueKey = false,
                IncludeAlternateVersions = true, IncludeOwnedItems = true
            });
            if (matches.Count != 1 || matches[0] is not Video item || item.Path != path ||
                item.Id == Guid.Empty || !File.Exists(path)) continue;
            var itemId = item.Id.ToString("N");
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE captures SET item_id=$item, size=$size
                WHERE capture_id=$id AND path=$path AND item_id IS NULL
                  AND NOT EXISTS (SELECT 1 FROM recordings WHERE (path=$path AND item_id<>$item)
                      OR (item_id=$item AND path<>$path));
                INSERT INTO recordings SELECT $item, $path, $size, $started, 'dvr' WHERE changes()=1
                ON CONFLICT(item_id) DO UPDATE SET path=excluded.path, size=excluded.size,
                  recorded_at=excluded.recorded_at, date_source='dvr';
                """;
            cmd.Parameters.AddWithValue("$item", itemId);
            cmd.Parameters.AddWithValue("$size", new FileInfo(path).Length);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$path", path);
            cmd.Parameters.AddWithValue("$started", started);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }
}
