using System.Runtime.CompilerServices;
using Jellyfin.Database.Implementations;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Configuration;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.ModernSearch;

// Jellyfin discovers ISearchProvider implementations via ApplicationHost.GetExports.
public sealed class Provider(SearchIndex index, IDbContextFactory<JellyfinDbContext> factory,
    IUserManager users, ILibraryManager library, IItemQueryHelpers helpers) : IExternalSearchProvider
{
    public string Name => "Modern Search";
    public int Priority => 10;
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    public bool CanSearch(SearchProviderQuery query) =>
        Plugin.Settings.Enabled && index.Snapshot is not null &&
        query.SearchTerm.Length is > 0 and <= 128 && query.Limit is not <= 0;

    async Task<IReadOnlyList<SearchResult>> ISearchProvider.SearchAsync(SearchProviderQuery query, CancellationToken ct)
    {
        var results = new List<SearchResult>();
        await foreach (var hit in SearchAsync(query, ct)) results.Add(hit);
        return results;
    }

    public async IAsyncEnumerable<SearchResult> SearchAsync(SearchProviderQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!CanSearch(query)) yield break;
        var settings = Plugin.Settings;
        var term = Query.Parse(query.SearchTerm, settings.EnablePinyin, settings.EnableLooseMatching);
        if (term.Key.Length == 0) yield break;
        var media = query.MediaTypes.Select(m => m.ToString()).ToArray();
        var ranked = new List<SearchResult>();
        foreach (var doc in index.Snapshot!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (query.IncludeItemTypes.Length > 0 ? !query.IncludeItemTypes.Contains(doc.Kind)
                : query.ExcludeItemTypes.Contains(doc.Kind)) continue;
            if (media.Length > 0 && !media.Contains(doc.Media)) continue;
            int score = doc.Score(term);
            if (score > 0) ranked.Add(new(doc.Id, score));
        }
        if (ranked.Count == 0) yield break;

        // Apply access and subtree restrictions before the manager's candidate limit.
        // A hidden best match must not displace a visible lower-ranked one.
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var scope = db.BaseItems.AsNoTracking().Where(e => !e.IsVirtualItem);
        var parent = query.ParentId.GetValueOrDefault();
        if (parent != Guid.Empty && library.GetItemById(parent) is not Folder) yield break;

        var userId = query.UserId.GetValueOrDefault();
        var user = userId == Guid.Empty ? null : users.GetUserById(userId);
        if (userId != Guid.Empty)
        {
            if (user is null) yield break;
            var access = new InternalItemsQuery(user)
            {
                IncludeItemTypes = query.IncludeItemTypes,
                ExcludeItemTypes = query.ExcludeItemTypes,
                IncludeItemsByName = parent == Guid.Empty
            };
            library.ConfigureUserAccess(access, user);
            scope = helpers.ApplyAccessFiltering(db, scope, access);
        }

        int remaining = query.Limit ?? 100;
        foreach (var batch in ranked.OrderByDescending(r => r.Score).ThenBy(r => r.ItemId).Chunk(400))
        {
            var ids = batch.Select(r => r.ItemId).ToArray();
            var allowed = await scope.Where(e => ids.Contains(e.Id)).Select(e => e.Id)
                .ToHashSetAsync(cancellationToken);
            if (parent != Guid.Empty && allowed.Count != 0)
            {
                // UserView and CollectionFolder ids need translating to physical roots.
                // GetItemList also handles nested folders and linked collections.
                var scoped = library.GetItemList(new InternalItemsQuery(user)
                {
                    ParentId = parent,
                    Recursive = true,
                    ItemIds = allowed.ToArray(),
                    EnableTotalRecordCount = false,
                    SkipDeserialization = true
                });
                allowed.IntersectWith(scoped.Select(item => item.Id));
            }
            foreach (var result in batch)
            {
                if (!allowed.Contains(result.ItemId)) continue;
                yield return result;
                if (--remaining == 0) yield break;
            }
        }
    }
}
