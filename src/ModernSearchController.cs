using Jellyfin.Data.Enums;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ModernSearch;

[ApiController, Authorize, Route("ModernSearch")]
public sealed class ModernSearchController(SearchIndex index, ISearchManager manager) : ControllerBase
{
    [HttpGet("Status"), Authorize(Policy = Policies.RequiresElevation)]
    public IActionResult Status() => Ok(index.Status);

    [HttpPost("Rebuild"), Authorize(Policy = Policies.RequiresElevation)]
    public IActionResult Rebuild()
    {
        index.Rebuild();
        return Accepted();
    }

    [HttpGet("Search")]
    public async Task<IActionResult> Search([FromQuery] string q, [FromQuery] Guid? parentId,
        [FromQuery] BaseItemKind? type, [FromQuery] int limit = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Length > 128 || limit is < 1 or > 100) return BadRequest();
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId)
            || (userId == Guid.Empty && !User.IsInRole("Administrator"))) return Forbid();
        var results = await manager.GetSearchHintsAsync(new SearchQuery
        {
            UserId = userId, ParentId = parentId, SearchTerm = q, Limit = limit,
            IncludeItemTypes = type.HasValue ? [type.Value] : []
        }, ct);
        return Ok(new
        {
            results.TotalRecordCount,
            Items = results.Items.Select(h => new
            {
                h.Item.Id, h.Item.Name, h.Item.OriginalTitle, h.Item.ProductionYear,
                Type = h.Item.GetBaseItemKind().ToString()
            })
        });
    }
}
