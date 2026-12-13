using System.Text.Json;
using System.Threading.Channels;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ModernSearch;

internal sealed record Source(Guid Id, string Type, string? Media, string? Name, string? Original);
internal sealed record Document(Guid Id, BaseItemKind Kind, string? Media, Title Name, Title? Original)
{
    public int Score(Query query)
    {
        int score = Name.Score(query);
        if (Original is not null) score = Math.Max(score, Original.Score(query) - 15);
        if (score <= 0) return 0;
        return score + (Kind is BaseItemKind.Movie or BaseItemKind.Series ? 5 : 0);
    }
}

internal sealed class IndexStore(string path)
{
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    public Dictionary<Guid, Document> Load()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS titles (id TEXT PRIMARY KEY, doc TEXT NOT NULL)";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT doc FROM titles";
        using var rows = cmd.ExecuteReader();
        var result = new Dictionary<Guid, Document>();
        while (rows.Read())
        {
            var doc = JsonSerializer.Deserialize<Document>(rows.GetString(0))!;
            result[doc.Id] = doc;
        }
        return result;
    }

    public void Save(IEnumerable<Guid> changed, Dictionary<Guid, Document> docs, CancellationToken ct)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var write = db.CreateCommand();
        write.Transaction = tx;
        write.CommandText = "INSERT OR REPLACE INTO titles (id,doc) VALUES ($id,$doc)";
        write.Parameters.Add("$id", SqliteType.Text);
        write.Parameters.Add("$doc", SqliteType.Text);
        using var delete = db.CreateCommand();
        delete.Transaction = tx;
        delete.CommandText = "DELETE FROM titles WHERE id=$id";
        delete.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in changed)
        {
            ct.ThrowIfCancellationRequested();
            if (docs.TryGetValue(id, out var doc))
            {
                write.Parameters[0].Value = id.ToString("N");
                write.Parameters[1].Value = JsonSerializer.Serialize(doc);
                write.ExecuteNonQuery();
            }
            else
            {
                delete.Parameters[0].Value = id.ToString("N");
                delete.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }
}

public sealed class SearchIndex(
    IDbContextFactory<JellyfinDbContext> factory, ILibraryManager library, IItemTypeLookup types,
    IApplicationPaths paths, ILogger<SearchIndex> logger) : BackgroundService
{
    private readonly Channel<Guid> _events = Channel.CreateUnbounded<Guid>(new() { SingleReader = true });
    private readonly IndexStore _store = new(Path.Combine(paths.DataPath, "modern-search-v1.db"));
    private volatile Document[]? _snapshot;
    private volatile string _state = "Starting";
    private long _lastSync;

    internal Document[]? Snapshot => _snapshot;
    public object Status => new { State = _state, Count = _snapshot?.Length ?? 0,
        LastSync = Interlocked.Read(ref _lastSync), Enabled = Plugin.Settings.Enabled };

    public void Rebuild() => _events.Writer.TryWrite(Guid.Empty);
    private void Changed(object? sender, ItemChangeEventArgs e) => _events.Writer.TryWrite(e.Item.Id);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        library.ItemAdded += Changed;
        library.ItemUpdated += Changed;
        library.ItemRemoved += Changed;
        try
        {
            var docs = new Dictionary<Guid, Document>();
            bool loaded = false, full = true;
            var kinds = types.BaseItemKindNames.GroupBy(t => t.Value)
                .ToDictionary(g => g.Key, g => g.First().Key);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (!loaded)
                    {
                        docs = _store.Load();
                        loaded = true;
                    }
                    var changes = new HashSet<Guid>();
                    bool force = false;
                    if (!full)
                    {
                        using var timer = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        timer.CancelAfter(TimeSpan.FromHours(6));
                        try { await _events.Reader.WaitToReadAsync(timer.Token); }
                        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { full = true; }
                        await Task.Delay(750, stoppingToken);
                        while (_events.Reader.TryRead(out var id))
                        {
                            if (id == Guid.Empty) force = full = true;
                            else changes.Add(id);
                            if (changes.Count > 2000) { full = true; break; }
                        }
                    }

                    _state = full ? "Building" : "Updating";
                    await using var db = await factory.CreateDbContextAsync(stoppingToken);
                    var items = db.BaseItems.AsNoTracking().Where(e => !e.IsVirtualItem && e.Name != null);
                    if (!full)
                    {
                        var ids = changes.ToArray();
                        items = items.Where(e => ids.Contains(e.Id));
                    }
                    var sources = await items.Select(e => new Source(e.Id, e.Type, e.MediaType, e.Name, e.OriginalTitle))
                        .ToListAsync(stoppingToken);
                    var removed = full ? docs.Keys.ToHashSet() : changes;
                    var dirty = new List<Guid>();
                    foreach (var row in sources)
                    {
                        stoppingToken.ThrowIfCancellationRequested();
                        if (!kinds.TryGetValue(row.Type, out var kind) || string.IsNullOrWhiteSpace(row.Name)) continue;
                        removed.Remove(row.Id);
                        var original = string.IsNullOrWhiteSpace(row.Original) || row.Original == row.Name ? null : row.Original;
                        if (!force && docs.TryGetValue(row.Id, out var current) && current.Name.Raw == row.Name
                            && current.Original?.Raw == original && current.Kind == kind && current.Media == row.Media) continue;
                        docs[row.Id] = new(row.Id, kind, row.Media, Title.Create(row.Name),
                            original is null ? null : Title.Create(original));
                        dirty.Add(row.Id);
                    }
                    foreach (var id in removed) docs.Remove(id);
                    if (dirty.Count + removed.Count > 0) _store.Save(dirty.Concat(removed), docs, stoppingToken);
                    _snapshot = docs.Values.ToArray();
                    Interlocked.Exchange(ref _lastSync, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    _state = "Ready";
                    if (full) logger.LogInformation("Modern Search ready with {Count} titles, {Changed} updated, {Removed} removed",
                        docs.Count, dirty.Count, removed.Count);
                    full = false;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception e)
                {
                    _state = "Error";
                    logger.LogError(e, "Modern Search sync failed, retrying in one minute");
                    loaded = false;
                    full = true;
                    await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
                }
            }
        }
        finally
        {
            library.ItemAdded -= Changed;
            library.ItemUpdated -= Changed;
            library.ItemRemoved -= Changed;
        }
    }
}
