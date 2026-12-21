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
[Authorize(Policy = "RequiresElevation")]
public sealed class RecordingHealthController : ControllerBase
{
    private static readonly HttpClient _httpClient = CreateHttpClient();
    private const long MaxReportBytes = 32L * 1024 * 1024;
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
        var fileName = packets ? "dvr_raw.jsonl" : "dvr_results.jsonl";
        var filePath = Path.Combine(_paths.DataPath, "recording-health", fileName);

        if (!System.IO.File.Exists(filePath))
        {
            return NoContent();
        }

        var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (stream.Length > MaxReportBytes)
        {
            stream.Dispose();
            return StatusCode(413);
        }

        Response.Headers.CacheControl = "no-store";
        return File(stream, "text/plain; charset=utf-8");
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
