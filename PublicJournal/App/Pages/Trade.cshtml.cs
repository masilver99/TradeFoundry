using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TradeFoundry.Publishing;

namespace TradeFoundry.PublicJournal.Pages;

/// <summary>A trade permalink: the trade's day with that trade open, and page metadata describing the trade for link previews.</summary>
public sealed class TradeModel(PublicationStore store) : PageModel
{
    public string Document { get; private set; } = "";

    public IActionResult OnGet(string id)
    {
        if (!PublicationValidation.IsTradeId(id) || store.Read() is not { } current
            || PublicationPresentation.FindTrade(current.Snapshot, id) is not { } found) return NotFound();
        if (!string.IsNullOrWhiteSpace(current.Snapshot.GoogleTagScript))
            Response.Headers.ContentSecurityPolicy = PublicJournalApplication.ContentSecurityPolicy(current.Snapshot.GoogleTagScript);
        var site = PublicJournalApplication.SiteUrl(Request);
        var media = store.LatestShareMedia(id, null) ?? store.LatestShareMedia(null, found.Date);
        Document = PublicationPresentation.Document(current.Snapshot, current.Status.PublishedUtc,
            image => $"/images/{current.Snapshot.SnapshotId:D}/{image}", "/", "/publication.css", siteUrl: site, tradeId: id,
            shareImageUrl: media is { } shared ? $"{site}media/{PublicationStore.ShareMediaFileName(shared.Id, shared.ContentType)}" : null);
        return Page();
    }
}
