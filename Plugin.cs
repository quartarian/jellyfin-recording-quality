#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.RecordingHealth;

public sealed class HealthConfig : BasePluginConfiguration { }

public sealed class Plugin : BasePlugin<HealthConfig>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer) { }

    public override string Name => "Recording Health";
    public override Guid Id => new("0f79a229-8063-43fc-a673-8a3e59d0f3b2");
    public override string Description => "Monitors DVR recording health and tuner signal quality.";

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo
        {
            Name = "RecordingHealth",
            DisplayName = "Recording Health",
            EnableInMainMenu = true,
            MenuIcon = "monitor_heart",
            EmbeddedResourcePath = "Jellyfin.Plugin.RecordingHealth.dashboard.html"
        }
    ];
}

[ApiController]
[Route("RecordingHealth")]
[Authorize(Policy = MediaBrowser.Common.Api.Policies.RequiresElevation)]
public sealed class RecordingHealthController : ControllerBase
{
    private static readonly HttpClient _httpClient = CreateHttpClient();
    private const int MaxStatusBytes = 128 * 1024;

    private readonly IApplicationPaths _paths;
    private readonly IServerConfigurationManager _configuration;

    public RecordingHealthController(IApplicationPaths paths, IServerConfigurationManager configuration)
    {
        _paths = paths;
        _configuration = configuration;
    }

    [HttpGet("Reports")]
    public IActionResult GetReports([FromQuery] bool packets = false)
    {
        Response.Headers.CacheControl = "no-store";
        using var db = ReportStore.Open(_paths, writable: false);
        if (db is null) return NoContent();
        var text = ReportStore.Read(db, packets);
        return text.Length == 0 ? NoContent() : Content(text, "text/plain; charset=utf-8");
    }

    [HttpGet("Captures")]
    public IActionResult GetCaptures()
    {
        Response.Headers.CacheControl = "no-store";
        using var db = ReportStore.Open(_paths, writable: false);
        if (db is null) return Content("[]", "application/json");
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT c.capture_id, c.item_id, c.path, c.size, c.title, c.channel, c.channel_name,
                   c.started_at, c.ended_at, c.status, c.tuner, count(s.t), coalesce(sum(s.state = 0), 0),
                   min(s.strength), min(s.quality),
                   -- Symbol quality reads 0 while a freshly tuned tuner acquires lock: ignore until first lock.
                   min(CASE WHEN s.t >= f.first THEN s.symbol END),
                   coalesce(sum(s.state = 0 AND s.symbol < 100 AND s.t >= f.first), 0),
                   t.state, t.tei, t.continuity, t.sync_losses, t.gap_seconds, t.position, t.live,
                   (SELECT j.status FROM jobs j WHERE j.item_id = c.item_id AND j.kind = 'decode')
            FROM captures c LEFT JOIN samples s USING(capture_id) LEFT JOIN transport t USING(capture_id)
              LEFT JOIN (SELECT capture_id, min(t) AS first FROM samples WHERE state = 0 AND symbol > 0 GROUP BY capture_id) f USING(capture_id)
            GROUP BY c.capture_id ORDER BY c.started_at DESC, c.capture_id DESC
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<Dictionary<string, object?>>();
        object? Value(int i) => r.IsDBNull(i) ? null : r.GetValue(i);
        while (r.Read())
        {
            var started = DateTime.Parse(r.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
            var ended = r.IsDBNull(8) ? DateTime.UtcNow
                : DateTime.Parse(r.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
            var seconds = Math.Max(0L, (long)(ended - started).TotalSeconds);
            list.Add(new()
            {
                ["capture_id"] = r.GetInt64(0), ["item_id"] = Value(1), ["path"] = r.GetString(2),
                ["size"] = Value(3), ["title"] = Value(4), ["channel"] = Value(5), ["channel_name"] = Value(6),
                ["started_at"] = r.GetString(7), ["ended_at"] = Value(8), ["status"] = r.GetString(9),
                ["tuner"] = Value(10), ["seconds"] = seconds, ["samples"] = r.GetInt64(11),
                ["coverage"] = seconds > 0 ? Math.Min(1.0, r.GetInt64(12) / (double)seconds) : 0.0,
                ["min_strength"] = Value(13), ["min_quality"] = Value(14), ["min_symbol"] = Value(15),
                ["symbol_dips"] = r.GetInt64(16),
                ["transport"] = r.IsDBNull(17) ? null : new Dictionary<string, object?>
                {
                    ["state"] = r.GetString(17), ["tei"] = r.GetInt64(18), ["continuity"] = r.GetInt64(19),
                    ["sync_losses"] = r.GetInt64(20), ["gap_seconds"] = r.GetDouble(21), ["position"] = r.GetDouble(22),
                    ["live"] = r.GetInt64(23) == 1
                },
                ["analysis"] = Value(24)
            });
        }

        return Content(JsonSerializer.Serialize(list), "application/json");
    }

    [HttpGet("Captures/{id:long}/Samples")]
    public IActionResult GetSamples([FromRoute] long id)
    {
        Response.Headers.CacheControl = "no-store";
        using var db = ReportStore.Open(_paths, writable: false);
        if (db is null) return NotFound();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT t, strength, quality, symbol, rate, state FROM samples WHERE capture_id=$id ORDER BY t";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        var rows = new List<object?[]>();
        while (r.Read())
        {
            rows.Add([r.GetInt64(0), r.IsDBNull(1) ? null : r.GetDouble(1), r.IsDBNull(2) ? null : r.GetDouble(2),
                r.IsDBNull(3) ? null : r.GetDouble(3), r.IsDBNull(4) ? null : r.GetDouble(4), r.GetInt64(5)]);
        }

        return Content(JsonSerializer.Serialize(rows), "application/json");
    }

    [HttpGet("Captures/{id:long}/Transport")]
    public IActionResult GetTransport([FromRoute] long id)
    {
        Response.Headers.CacheControl = "no-store";
        using var db = ReportStore.Open(_paths, writable: false);
        if (db is null) return NotFound();
        List<long[]> Rows(string sql, int columns)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            var rows = new List<long[]>();
            while (r.Read()) rows.Add(Enumerable.Range(0, columns).Select(i => r.GetInt64(i)).ToArray());
            return rows;
        }

        var seconds = Rows("SELECT t, tei, continuity, sync_losses FROM transport_seconds WHERE capture_id=$id ORDER BY t", 4);
        using var gapsCmd = db.CreateCommand();
        gapsCmd.CommandText = "SELECT t, seconds FROM transport_gaps WHERE capture_id=$id ORDER BY t";
        gapsCmd.Parameters.AddWithValue("$id", id);
        using var g = gapsCmd.ExecuteReader();
        var gaps = new List<double[]>();
        while (g.Read()) gaps.Add([g.GetInt64(0), g.GetDouble(1)]);
        return Content(JsonSerializer.Serialize(new { seconds, gaps }), "application/json");
    }

    [HttpGet("Tuners")]
    public async Task<IActionResult> GetTuners(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";

        var liveTv = _configuration.GetConfiguration("livetv");
        if (liveTv is not MediaBrowser.Model.LiveTv.LiveTvOptions options)
        {
            return Ok(Array.Empty<object>());
        }

        var hosts = options.TunerHosts?
            .Where(h => string.Equals(h.Type, "hdhomerun", StringComparison.OrdinalIgnoreCase))
            .ToList() ?? [];

        if (hosts.Count == 0)
        {
            return Ok(Array.Empty<object>());
        }

        var tasks = hosts.Select((host, index) => PollHostAsync(host, index + 1, cancellationToken));
        var results = await Task.WhenAll(tasks);

        return Ok(results);
    }

    private static async Task<object> PollHostAsync(MediaBrowser.Model.LiveTv.TunerHostInfo host, int deviceIndex, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(host.Url)
                || !Uri.TryCreate(host.Url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || !string.IsNullOrEmpty(uri.UserInfo))
            {
                return new { device = deviceIndex, offline = true, tuners = Array.Empty<object>() };
            }

            var statusUri = new UriBuilder(uri)
            {
                Path = "/status.json",
                Query = string.Empty,
                Fragment = string.Empty
            };

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));

            using var response = await _httpClient.GetAsync(statusUri.Uri, HttpCompletionOption.ResponseContentRead, cts.Token);
            response.EnsureSuccessStatusCode();

            var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token);
            var root = JsonNode.Parse(bytes) as JsonArray ?? throw new JsonException();

            var tuners = new List<object>();
            if (root is not null)
            {
                foreach (var node in root)
                {
                    if (node is not JsonObject tuner)
                    {
                        continue;
                    }

                    if (!tuner.TryGetPropertyValue("Resource", out var resNode) || resNode is null)
                    {
                        continue;
                    }

                    var resource = resNode.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(resource))
                    {
                        continue;
                    }

                    tuners.Add(new
                    {
                        resource,
                        channel = GetStringOrNull(tuner, "VctNumber"),
                        name = GetStringOrNull(tuner, "VctName"),
                        strength = GetDoubleOrNull(tuner, "SignalStrengthPercent"),
                        quality = GetDoubleOrNull(tuner, "SignalQualityPercent"),
                        symbol = GetDoubleOrNull(tuner, "SymbolQualityPercent"),
                        rate = GetDoubleOrNull(tuner, "NetworkRate")
                    });
                }
            }

            return new { device = deviceIndex, offline = false, tuners };
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new { device = deviceIndex, offline = true, tuners = Array.Empty<object>() };
        }
    }

    private static string? GetStringOrNull(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        return node.ToString();
    }

    private static double? GetDoubleOrNull(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        return double.TryParse(node.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value) ? value : null;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(3),
            MaxResponseContentBufferSize = MaxStatusBytes
        };
    }
}
