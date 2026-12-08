using System.Globalization;
using ImageMagick;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Services;
using TradeFoundry.Services.Ai;
using TradeFoundry.Services.Social;

namespace TradeFoundry.Pages;

/// <summary>Shares one completed trade, or a trading day's recap, and lists what was already shared.</summary>
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ShareModel(TradeFoundryDb database, SocialShareService sharing, SocialSummaryService summaries) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid JournalId { get; set; }
    [BindProperty(SupportsGet = true)] public string? ReviewKey { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? Date { get; set; }
    [BindProperty(SupportsGet = true)] public string? Units { get; set; }

    public Journal Journal { get; private set; } = null!;
    public ShareDraft? Draft { get; private set; }
    public string? Problem { get; private set; }
    public IReadOnlyList<SocialAccount> Accounts { get; private set; } = [];
    public IReadOnlyList<SocialPost> Posts { get; private set; } = [];
    public IReadOnlyList<TradeReviewAttachment> Attachments { get; private set; } = [];
    /// <summary>Day only: each completed trade's posts and skips.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<SocialPost>> TradePosts { get; private set; } = new Dictionary<string, IReadOnlyList<SocialPost>>();
    public string? FlashMessage { get; private set; }
    public string? FlashKind { get; private set; }
    public string? HighlightPosts { get; private set; }

    public bool IsDay => ReviewKey is null;
    /// <summary>Day recaps can have their commentary written from the day's journal by the AI connection.</summary>
    public bool CanSummarize => IsDay && summaries.Enabled;
    /// <summary>Per-platform commentary from the composer (generated summaries), keyed by platform.</summary>
    [BindProperty] public Dictionary<string, string>? PlatformCommentary { get; set; }
    public string BasePath => $"/journal/{JournalId:D}/share";
    public string SubjectQuery => ReviewKey is { } key ? $"reviewKey={Uri.EscapeDataString(key)}" : $"date={Date!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

    public IActionResult OnGet()
    {
        if (!Load()) return NotFound();
        FlashMessage = TempData["FlashMessage"] as string;
        FlashKind = TempData["FlashKind"] as string ?? "success";
        HighlightPosts = TempData["SharePosts"] as string;
        return Page();
    }

    /// <summary>The generated card in the chosen units, for the composer preview.</summary>
    public IActionResult OnGetCard()
    {
        if (!Load() || Draft is null) return NotFound();
        return sharing.RenderCard(Draft) is { } png ? File(png, "image/png") : NotFound();
    }

    /// <summary>The exact image a post went out with. <paramref name="png"/> converts it for the clipboard, which only takes PNG.</summary>
    public IActionResult OnGetPostImage(Guid postId, bool png = false)
    {
        if (database.GetSocialPostImage(JournalId, postId) is not { } image) return NotFound();
        if (!png || image.ContentType == "image/png") return File(image.Content, image.ContentType);
        using var converted = new MagickImage(image.Content) { Format = MagickFormat.Png };
        return File(converted.ToByteArray(), "image/png");
    }

    public async Task<IActionResult> OnPostShareAsync(string header, string? commentary, string? image, List<string>? platforms, List<string>? links, List<string>? threads,
        bool publishFirst, CancellationToken cancellationToken)
    {
        if (!Load() || Draft is null) return NotFound();
        return await Run(async () =>
        {
            var request = BuildRequest(header, commentary, image, platforms, links, threads, publishFirst);
            return Summarize(await sharing.ShareAsync(request, cancellationToken));
        });
    }

    public async Task<IActionResult> OnPostThreadAsync(string header, string? commentary, string? image, List<string>? platforms, List<string>? links,
        List<string>? threadTrades, bool publishFirst, CancellationToken cancellationToken)
    {
        if (!Load() || Draft is null || !IsDay) return NotFound();
        return await Run(async () =>
        {
            var request = BuildRequest(header, commentary, image, platforms, links, platforms, publishFirst);
            return Summarize(await sharing.ShareDayThreadAsync(request, threadTrades ?? [], cancellationToken));
        });
    }

    /// <summary>Writes a summary of the day's journal that fits one platform after the first line and link. Returns JSON for the composer.</summary>
    public async Task<IActionResult> OnPostSummaryAsync(string platform, string? header, bool includeLink, CancellationToken cancellationToken)
    {
        if (database.GetJournal(JournalId) is null || !IsDay || Date is null) return NotFound();
        try
        {
            var summary = await summaries.SummarizeDayAsync(JournalId, Date.Value, platform, header ?? "", includeLink, Units, cancellationToken);
            return new JsonResult(new { text = summary.Text, length = summary.Length, budget = summary.Budget, max = summary.MaxCharacters });
        }
        catch (Exception ex) when (ex is InvalidOperationException or AiProviderException or HttpRequestException or OperationCanceledException)
        {
            var message = ex is OperationCanceledException ? "The AI request timed out. Try again." : ex.Message;
            return new JsonResult(new { error = message }) { StatusCode = StatusCodes.Status400BadRequest };
        }
    }

    public IActionResult OnPostConfirm(Guid postId, string? url) => Act(() =>
    {
        var post = sharing.ConfirmManual(JournalId, postId, url);
        return $"Marked as posted on {SocialPlatforms.Label(post.Platform)}.";
    });

    public IActionResult OnPostDiscard(Guid postId) => Act(() =>
        database.DiscardSocialPost(JournalId, postId) ? "Removed from the list." : throw new InvalidOperationException("Only entries that never went out can be removed."));

    public IActionResult OnPostRemoved(Guid postId) => Act(() =>
        database.CompleteSocialPost(JournalId, postId, SocialPostStatuses.Removed) is not null
            ? "Marked as deleted on the platform. It stays in the history."
            : throw new InvalidOperationException("Only posted entries can be marked as deleted."));

    public async Task<IActionResult> OnPostRetryAsync(Guid postId, CancellationToken cancellationToken)
    {
        if (!Load()) return NotFound();
        return await Run(async () =>
        {
            var outcome = await sharing.RetryAsync(JournalId, postId, cancellationToken);
            return Summarize([outcome]);
        });
    }

    public IActionResult OnPostSkip(string tradeKey) => Act(() => { sharing.Skip(JournalId, tradeKey); return "Trade skipped. It won't be suggested for sharing."; });

    private ShareRequest BuildRequest(string header, string? commentary, string? image, List<string>? platforms, List<string>? links, List<string>? threads, bool publishFirst) =>
        new(Draft!.Subject, Units ?? Draft.Units, header ?? "", commentary ?? "", image ?? "none",
            (platforms ?? []).Where(SocialPlatforms.IsValid).Select(platform => new SharePlatformChoice(platform,
                links?.Contains(platform) == true && Draft.LinkState != ShareLinkState.NotConfigured, threads?.Contains(platform) == true,
                PlatformCommentary?.GetValueOrDefault(platform) is { } own && !string.IsNullOrWhiteSpace(own) ? own : null)).ToArray(),
            publishFirst, JournalFilterRequest.Resolve(HttpContext, Journal));

    private string Summarize(IReadOnlyList<ShareOutcome> outcomes)
    {
        TempData["SharePosts"] = string.Join(',', outcomes.Select(outcome => outcome.Post.Id.ToString("N")));
        var posted = outcomes.Where(outcome => outcome.Post.IsLive).Select(outcome => SocialPlatforms.Label(outcome.Platform)).Distinct().ToArray();
        var manual = outcomes.Where(outcome => outcome.Post.Status == SocialPostStatuses.Pending).Select(outcome => SocialPlatforms.Label(outcome.Platform)).Distinct().ToArray();
        var failed = outcomes.Where(outcome => outcome.Error is not null).ToArray();
        var parts = new List<string>();
        if (posted.Length > 0) parts.Add($"Posted to {string.Join(", ", posted)}.");
        if (manual.Length > 0) parts.Add($"Finish {string.Join(", ", manual)} below: copy the image, open the composer, post, then mark it posted.");
        foreach (var failure in failed) parts.Add($"{SocialPlatforms.Label(failure.Platform)} failed: {failure.Error}");
        if (failed.Length > 0) TempData["FlashKind"] = posted.Length > 0 || manual.Length > 0 ? "warning" : "error";
        return string.Join(" ", parts);
    }

    private async Task<IActionResult> Run(Func<Task<string>> work)
    {
        try { TempData["FlashMessage"] = await work(); }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            TempData["FlashMessage"] = ex is TaskCanceledException ? "The request timed out. Check the platform before trying again." : ex.Message;
            TempData["FlashKind"] = "error";
        }
        return Redirect($"{BasePath}?{SubjectQuery}{(Units is null ? "" : $"&units={Uri.EscapeDataString(Units)}")}");
    }

    private IActionResult Act(Func<string> work)
    {
        if (database.GetJournal(JournalId) is null) return NotFound();
        return Run(() => Task.FromResult(work())).GetAwaiter().GetResult();
    }

    private bool Load()
    {
        if (database.GetJournal(JournalId) is not { } journal) return false;
        Journal = journal;
        if (ReviewKey is null && Date is null) return false;
        Accounts = database.GetSocialAccounts().Where(account => account.Enabled).ToArray();
        try
        {
            Draft = sharing.Draft(new ShareSubject(JournalId, Date ?? default, ReviewKey), Units);
            Date = Draft.Subject.Date;
        }
        catch (InvalidOperationException ex)
        {
            Problem = ex.Message;
            if (ReviewKey is not null && database.GetTradeByReviewKey(JournalId, ReviewKey) is null) return false;
        }
        if (ReviewKey is { } key)
        {
            Posts = database.GetSocialPostsForTrade(JournalId, key);
            Attachments = database.GetTradeReviewAttachments(JournalId, key).Where(item => SocialShareService.IsShareableAttachment(item.ContentType)).ToArray();
        }
        else if (Date is { } date)
        {
            var all = database.GetSocialPostsForDay(JournalId, date);
            Posts = all.Where(post => post.Kind == SocialPostKinds.Day).ToArray();
            TradePosts = all.Where(post => post.ReviewKey is not null).GroupBy(post => post.ReviewKey!)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<SocialPost>)group.ToArray(), StringComparer.Ordinal);
        }
        return true;
    }

    public SocialAccount Account(string platform) => database.GetSocialAccount(platform);

    public bool CanRetry(SocialPost post) => sharing.CanRetry(post);

    /// <summary>What "publish first" would publish: the current journal filter, as on the Publishing page.</summary>
    public string PublishScope => JournalFilterRequest.Resolve(HttpContext, Journal) is { IsActive: true } filter ? $"the journal filter ({filter.Summary})" : "the entire journal history";

    /// <summary>The composer address for a pending manual post, replying on X when the day's thread has a known post.</summary>
    public string? ComposeUrl(SocialPost post)
    {
        var parent = post.ParentId is { } parentId ? database.GetSocialPost(JournalId, parentId) : null;
        return SocialIntents.Compose(Account(post.Platform), post.Text, parent?.RemoteUrl);
    }

    public bool LinkOnByDefault(SocialAccount account) => Draft?.LinkState != ShareLinkState.NotConfigured && account.EffectiveLinkPolicy switch
    {
        SocialLinkPolicies.Always => true,
        SocialLinkPolicies.Summary => IsDay,
        _ => false
    };

    public bool ChangedSincePosted(SocialPost post)
    {
        if (!post.IsLive || Draft is null) return false;
        if (post.ReviewKey is not null) return Draft.Trade is { } trade && sharing.ChangedSincePosted(post, sharing.CurrentValues(JournalId, trade));
        return post.Values.NetPnl != Draft.Values.NetPnl || post.Values.TradeCount != Draft.Values.TradeCount;
    }

    public string Local(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, TimeZoneCatalog.Resolve(Journal.TimeZone)).ToString("MMM d · HH:mm", CultureInfo.InvariantCulture);

    public string Result(Trade trade) => SocialShareService.Format(SocialUnits.Currency, Journal.Currency, trade.NetPnl, null, trade.AveragePoints);
}
