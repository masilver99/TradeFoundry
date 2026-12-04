using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Services;

namespace TradeFoundry.Pages;

/// <summary>
/// A trader-named page of pinned tiles. The view is a shell; custom-pages.js fills each tile from its
/// source page. The POST handlers are JSON endpoints used from every page by the pin menu and sidebar.
/// </summary>
[Authorize]
public sealed class CustomPageModel(TradeFoundryDb database) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid JournalId { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? PageId { get; set; }

    public Journal Journal { get; private set; } = new();
    public CustomPage CustomPage { get; private set; } = null!;

    public IActionResult OnGet()
    {
        var journal = database.GetJournal(JournalId);
        if (journal is null) return NotFound();
        if (PageId is not { } pageId) return Redirect($"/journal/{JournalId:D}/overview");
        var page = database.GetCustomPage(JournalId, pageId);
        if (page is null) return NotFound();
        Journal = journal;
        CustomPage = page;
        JournalFilterRequest.Resolve(HttpContext, journal);
        return Page();
    }

    public IActionResult OnPostCreate(string? name) =>
        Respond(() => database.CreateCustomPage(JournalId, name));

    public IActionResult OnPostRename(Guid pageId, string? name) =>
        Respond(() => database.RenameCustomPage(JournalId, pageId, name));

    public IActionResult OnPostDelete(Guid pageId)
    {
        if (database.GetJournal(JournalId) is null || !database.DeleteCustomPage(JournalId, pageId)) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(new { redirect = $"/journal/{JournalId:D}/overview" });
    }

    public IActionResult OnPostPin(Guid pageId, string? source, string? tileKey, string? title) =>
        Respond(() => database.PinCustomPageTile(JournalId, pageId, source, tileKey, title));

    public IActionResult OnPostUnpin(Guid pageId, string? source, string? tileKey) =>
        Respond(() => database.UnpinCustomPageTile(JournalId, pageId, source, tileKey));

    public IActionResult OnPostReorder(Guid pageId, List<Guid> tileIds, int revision) =>
        Respond(() => database.ReorderCustomPageTiles(JournalId, pageId, tileIds ?? new List<Guid>(), revision));

    /// <summary>The JSON shape the browser keeps for one page.</summary>
    public static object Payload(CustomPage page) => new
    {
        id = page.Id,
        name = page.Name,
        url = page.Url,
        revision = page.Revision,
        tiles = page.Tiles.Select(tile => new { id = tile.Id, source = tile.Source, tileKey = tile.TileKey, title = tile.Title, position = tile.Position })
    };

    private IActionResult Respond(Func<CustomPage> action)
    {
        if (database.GetJournal(JournalId) is null) return NotFound();
        Response.Headers.CacheControl = "no-store";
        try
        {
            return new JsonResult(new { page = Payload(action()) });
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (CustomPageConflictException exception)
        {
            return new JsonResult(new { message = exception.Message, revision = exception.CurrentRevision }) { StatusCode = StatusCodes.Status409Conflict };
        }
        catch (InvalidOperationException exception)
        {
            return new JsonResult(new { message = exception.Message }) { StatusCode = StatusCodes.Status422UnprocessableEntity };
        }
    }
}
