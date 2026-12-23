using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RecordingHealth;

internal static class ReportStore
{
    public static SqliteConnection? Open(IApplicationPaths paths, bool writable)
    {
        var file = Path.Combine(paths.DataPath, "recording-health", "reports.db");
        if (!writable && !File.Exists(file)) return null;
        if (writable) Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file,
            Mode = writable ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            db.Open();
            // Upgrades databases written by migrate.py or older plugin versions in place.
            Schema.Ensure(db);
            if (!writable) Schema.Exec(db, "PRAGMA query_only=1");
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public static string Read(SqliteConnection db, bool packets)
    {
        // Keep the scanner interchange format for the dashboard's local file reader.
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT json_set(
                CASE WHEN s.kind = 'decode' THEN json_set(s.metrics, '$.size', r.size,
                    '$.damage_map', json((SELECT json_group_array(json_array(second, blocks, video, audio, warnings))
                        FROM (SELECT * FROM damage WHERE item_id=r.item_id ORDER BY second))))
                ELSE json_set(s.metrics, '$.bytes', r.size) END,
                '$.path', r.path, '$.item_id', r.item_id,
                '$.recorded_at', r.recorded_at, '$.date_source', r.date_source)
            FROM recordings r JOIN scans s ON r.item_id=s.item_id
            WHERE s.kind=$kind ORDER BY r.recorded_at DESC, r.path
            """;
        query.Parameters.AddWithValue("$kind", packets ? "transport" : "decode");
        using var reader = query.ExecuteReader();
        var result = new System.Text.StringBuilder();
        while (reader.Read()) result.AppendLine(reader.GetString(0));
        return result.ToString();
    }
}

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddHostedService<RemovalListener>();
        services.AddSingleton<DvrMonitor>();
        services.AddHostedService(provider => provider.GetRequiredService<DvrMonitor>());
    }
}

internal sealed class RemovalListener(ILibraryManager library, IApplicationPaths paths, DvrMonitor monitor,
    ILogger<RemovalListener> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        library.ItemRemoved += Removed;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemRemoved -= Removed;
        return Task.CompletedTask;
    }

    internal static bool ReplacementExists(string file)
    {
        var stem = Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file));
        return new[] { ".ts", ".mkv", ".mp4", ".m4v" }.Any(ext => File.Exists(stem + ext));
    }

    // Deleting the only recording in a show folder removes the folder too. A missing folder still
    // counts as deleted when its library root is there with other content; an unmounted or empty
    // root does not.
    internal static bool Deleted(string file, IEnumerable<string> roots)
    {
        if (File.Exists(file)) return false;
        if (Directory.Exists(Path.GetDirectoryName(file))) return true;
        return roots.Any(root =>
        {
            var relative = Path.GetRelativePath(root, file);
            return !Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any();
        });
    }

    private void Removed(object? sender, ItemChangeEventArgs args)
    {
        var item = args.Item;
        if (item?.Path is not string file ||
            !(file.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
              file.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))) return;
        try
        {
            // v12 can remove a catalog row during a version regroup. It need not
            // mean that the physical recording (or its analysis job) was deleted.
            var roots = library.GetVirtualFolders().SelectMany(f => f.Locations ?? []).ToArray();
            if (!Deleted(file, roots)) return;
            monitor.CancelAnalysis(item.Id.ToString("N"));
            // A post-processor or compression may have replaced the .ts with a converted file.
            // That isn't a deletion: keep the evidence so it can follow the new file.
            if (ReplacementExists(file)) return;
            using var db = ReportStore.Open(paths, writable: true);
            if (db is null) return;
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM recordings WHERE item_id=$id AND path=$path;" +
                "DELETE FROM jobs WHERE item_id=$id AND path=$path;" +
                "DELETE FROM captures WHERE path=$path AND (item_id IS NULL OR item_id=$id) AND status <> 'recording';";
            cmd.Parameters.AddWithValue("$id", item.Id.ToString("N"));
            cmd.Parameters.AddWithValue("$path", file);
            if (!Deleted(file, roots) || ReplacementExists(file)) return;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not remove recording report {Id}", item.Id);
        }
    }
}
