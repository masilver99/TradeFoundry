using ImageMagick;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Publishing;
using TradeFoundry.Services.Ai;

namespace TradeFoundry.Services.Social;

/// <summary>What is being shared: a completed trade, or a trading day's summary.</summary>
public sealed record ShareSubject(Guid JournalId, DateOnly Date, string? ReviewKey)
{
    public string Kind => ReviewKey is null ? SocialPostKinds.Day : SocialPostKinds.Trade;
}

/// <summary>Where the public journal link stands for a subject.</summary>
public enum ShareLinkState
{
    /// <summary>No public website is set up for this journal.</summary>
    NotConfigured,
    /// <summary>A website is set up, but what it shows doesn't include this trade or day yet.</summary>
    NotPublished,
    Ready
}

/// <summary>Everything the composer shows for a subject: the default wording, the numbers, and the link.</summary>
public sealed record ShareDraft
{
    public required ShareSubject Subject { get; init; }
    public required string Title { get; init; }
    public required string Header { get; init; }
    public required string Headline { get; init; }
    public required int Tone { get; init; }
    public required string Units { get; init; }
    public required string Alt { get; init; }
    public required SocialPostedValues Values { get; init; }
    public required IReadOnlyList<string> AvailableUnits { get; init; }
    public ShareLinkState LinkState { get; init; }
    public string? LinkUrl { get; init; }
    /// <summary>The address the link will have once the journal is published, when it isn't yet.</summary>
    public string? PendingLinkUrl { get; init; }
    public string? PublicTradeId { get; init; }
    public bool HasChart { get; init; }
    public Trade? Trade { get; init; }
    public IReadOnlyList<Trade> DayTrades { get; init; } = [];
}

/// <summary>The trader's choices for one platform.</summary>
/// <summary>One platform of a share. <paramref name="Commentary"/>, when set, replaces the shared commentary on this platform only.</summary>
public sealed record SharePlatformChoice(string Platform, bool IncludeLink, bool InThread, string? Commentary = null);

/// <summary>A share from the composer. <paramref name="Image"/> is "chart" (the generated card), "attachment:{id}" or "none".</summary>
public sealed record ShareRequest(ShareSubject Subject, string Units, string Header, string Commentary, string Image, IReadOnlyList<SharePlatformChoice> Platforms,
    bool PublishFirst = false, JournalFilterScope? PublishFilter = null);

/// <summary>The result for one platform. A manual share has <paramref name="ComposeUrl"/> to open and stays pending until confirmed.</summary>
public sealed record ShareOutcome(string Platform, SocialPost Post, string? ComposeUrl, string? Error);

public sealed class SocialShareService
{
    public const string CredentialPurpose = "TradeFoundry.SocialCredential.v1";
    private readonly TradeFoundryDb _database;
    private readonly TradeReviewService _reviews;
    private readonly PublicationWorkflow _publishing;
    private readonly IDataProtector _protector;
    private readonly IReadOnlyDictionary<string, ISocialPlatformClient> _clients;
    private readonly TimeProvider _time;

    public SocialShareService(TradeFoundryDb database, TradeReviewService reviews, PublicationWorkflow publishing, IDataProtectionProvider protection,
        IEnumerable<ISocialPlatformClient> clients, TimeProvider? time = null)
    {
        _database = database;
        _reviews = reviews;
        _publishing = publishing;
        _protector = protection.CreateProtector(CredentialPurpose);
        _clients = clients.ToDictionary(client => client.Platform, StringComparer.Ordinal);
        _time = time ?? TimeProvider.System;
    }

    // ---------------------------------------------------------------- accounts

    /// <summary>
    /// Saves a platform's settings. A new credential is checked with the platform first, which also learns the account's
    /// handle, id and post length; a rejected credential is not saved.
    /// </summary>
    public async Task<SocialAccount> SaveAccountAsync(string platform, bool enabled, string handle, string server, string? credential, bool clearCredential,
        string linkPolicy, CancellationToken cancellationToken)
    {
        var current = _database.GetSocialAccount(platform);
        var account = current with
        {
            Enabled = enabled, Handle = handle.Trim(), LinkPolicy = SocialLinkPolicies.IsValid(linkPolicy) ? linkPolicy : SocialLinkPolicies.Default(platform),
            Server = platform switch
            {
                SocialPlatforms.Mastodon when string.IsNullOrWhiteSpace(server) => "",
                SocialPlatforms.Mastodon or SocialPlatforms.Bluesky when !string.IsNullOrWhiteSpace(server) => SocialHttp.BaseUrl(server, platform).AbsoluteUri.TrimEnd('/'),
                SocialPlatforms.Bluesky => "https://bsky.social",
                _ => ""
            }
        };
        if (platform == SocialPlatforms.Mastodon && enabled && string.IsNullOrWhiteSpace(account.Server))
            throw new InvalidOperationException("Enter your Mastodon server, such as https://mastodon.social.");
        if (clearCredential || current.Server != account.Server && string.IsNullOrWhiteSpace(credential))
            account = account with { ProtectedCredential = "", CredentialExpiresUtc = null, CredentialRefreshedUtc = null, RemoteUserId = "", MaxCharacters = null };
        if (!string.IsNullOrWhiteSpace(credential))
        {
            if (!SocialPlatforms.SupportsApi(platform)) throw new InvalidOperationException("X is shared by copying and opening the post, so it needs no credential.");
            if (platform == SocialPlatforms.Telegram && string.IsNullOrWhiteSpace(account.Handle))
                throw new InvalidOperationException("Enter the Telegram channel or group the bot posts to, such as @mychannel.");
            var secret = credential.Trim();
            account = await Apply(account, secret, await Client(platform).VerifyAsync(account, secret, cancellationToken));
        }
        else if (platform == SocialPlatforms.Telegram && account.HasCredential && account.Handle != current.Handle)
        {
            // A new channel for the saved bot: check it, so posts go to the chat id of the channel now named.
            var secret = Unprotect(account);
            account = await Apply(account, secret, await Client(platform).VerifyAsync(account, secret, cancellationToken));
        }
        _database.SaveSocialAccount(account);
        return account;
    }

    /// <summary>Checks the stored credential again (and refreshes a Threads token).</summary>
    public async Task<SocialAccount> TestAccountAsync(string platform, CancellationToken cancellationToken)
    {
        var account = _database.GetSocialAccount(platform);
        if (!account.HasCredential) throw new InvalidOperationException($"Save a {SocialPlatforms.Label(platform)} credential first.");
        var secret = Unprotect(account);
        account = await Apply(account, secret, await Client(platform).VerifyAsync(account, secret, cancellationToken));
        _database.SaveSocialAccount(account);
        return account;
    }

    private Task<SocialAccount> Apply(SocialAccount account, string secret, SocialCredentialCheck check)
    {
        var refreshed = check.NewCredential is { Length: > 0 };
        return Task.FromResult(account with
        {
            Handle = check.Handle, RemoteUserId = check.RemoteUserId, MaxCharacters = check.MaxCharacters,
            ProtectedCredential = _protector.Protect(refreshed ? check.NewCredential! : secret),
            CredentialExpiresUtc = check.ExpiresUtc,
            CredentialRefreshedUtc = refreshed || account.CredentialRefreshedUtc is null ? _time.GetUtcNow() : account.CredentialRefreshedUtc
        });
    }

    private string Unprotect(SocialAccount account)
    {
        try { return _protector.Unprotect(account.ProtectedCredential); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException)
        { throw new InvalidOperationException($"The saved {SocialPlatforms.Label(account.Platform)} credential can't be read on this machine. Enter it again in Settings → Social."); }
    }

    private ISocialPlatformClient Client(string platform) =>
        _clients.TryGetValue(platform, out var client) ? client : throw new InvalidOperationException($"{SocialPlatforms.Label(platform)} posting isn't available.");

    // ---------------------------------------------------------------- drafts

    public ShareDraft Draft(ShareSubject subject, string? units = null)
    {
        var journal = _database.GetJournal(subject.JournalId) ?? throw new InvalidOperationException("Journal was not found.");
        var zone = TimeZoneCatalog.Resolve(journal.TimeZone);
        var chosen = SocialUnits.IsValid(units) ? units! : _database.GetSocialOptions().Units;
        var published = _publishing.Published(subject.JournalId);
        var site = published?.SiteUrl ?? _publishing.ConfiguredSite(subject.JournalId);
        var configured = site is not null;
        if (subject.ReviewKey is { } reviewKey)
        {
            var trade = _database.GetTradeByReviewKey(subject.JournalId, reviewKey) ?? throw new InvalidOperationException("That trade no longer exists.");
            if (!IsCompleted(trade)) throw new InvalidOperationException("Only completed trades can be shared.");
            var r = RMultiple(subject.JournalId, trade);
            var available = new List<string> { SocialUnits.Currency, SocialUnits.Points };
            if (r is not null) available.Insert(1, SocialUnits.R);
            if (!available.Contains(chosen)) chosen = SocialUnits.Points;
            var values = TradeValues(subject.JournalId, trade);
            var headline = Format(chosen, journal.Currency, trade.NetPnl, r, trade.AveragePoints);
            var id = PublicationExportService.PublicTradeId(subject.JournalId, trade);
            var inSnapshot = published?.Index.HasTrade(id) == true;
            var instrument = string.IsNullOrWhiteSpace(trade.Instrument) ? trade.Symbol : trade.Instrument;
            var abbreviation = ZoneAbbreviation(zone, trade.EntryUtc);
            var header = $"{(IsShort(trade) ? "Short" : "Long")} {instrument} · in {Local(trade.EntryUtc, zone)} → out {Local(trade.ExitUtc!.Value, zone)} {abbreviation} · {headline}";
            var stop = trade.InitialStopPrice is { } s ? $", initial stop {Price(s)}" : "";
            var target = trade.InitialTargetPrice is { } t ? $", initial target {Price(t)}" : "";
            return new ShareDraft
            {
                Subject = subject with { Date = JournalFilter.TradeDate(trade, zone) }, Trade = trade,
                Title = $"{instrument} {trade.Direction} · {JournalFilter.TradeDate(trade, zone).ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}",
                Header = header, Headline = headline, Tone = Math.Sign(trade.NetPnl), Units = chosen, AvailableUnits = available, Values = values,
                Alt = $"Candlestick chart of {instrument}. {(IsShort(trade) ? "Short" : "Long")} entry at {Price(trade.EntryPrice)} at {Local(trade.EntryUtc, zone)}, "
                    + $"exit at {Price(trade.ExitPrice ?? trade.EntryPrice)} at {Local(trade.ExitUtc.Value, zone)} {abbreviation}{stop}{target}. Result {headline}.",
                LinkState = inSnapshot ? ShareLinkState.Ready : configured ? ShareLinkState.NotPublished : ShareLinkState.NotConfigured,
                LinkUrl = inSnapshot ? $"{published!.SiteUrl}trade/{id}" : null, PendingLinkUrl = configured && !inSnapshot ? $"{site}trade/{id}" : null, PublicTradeId = id,
                HasChart = TryBars(trade) is { Bars.Count: > 0 }
            };
        }

        var trades = DayTrades(subject.JournalId, subject.Date, zone);
        if (trades.Count == 0) throw new InvalidOperationException("There are no completed trades on that day to summarize.");
        var rs = trades.Select(trade => RMultiple(subject.JournalId, trade)).ToArray();
        var dayUnits = new List<string> { SocialUnits.Currency, SocialUnits.Points };
        if (rs.All(value => value is not null)) dayUnits.Insert(1, SocialUnits.R);
        if (!dayUnits.Contains(chosen)) chosen = SocialUnits.Points;
        var net = trades.Sum(trade => trade.NetPnl);
        var dayHeadline = Format(chosen, journal.Currency, net, rs.All(value => value is not null) ? rs.Sum(value => value!.Value) : null, trades.Sum(trade => trade.AveragePoints));
        var wins = trades.Count(trade => trade.NetPnl > 0);
        var losses = trades.Count(trade => trade.NetPnl < 0);
        var dayInSnapshot = published?.Index.HasDay(subject.Date, trades.Count) == true;
        return new ShareDraft
        {
            Subject = subject, DayTrades = trades,
            Title = subject.Date.ToString("dddd, MMMM d, yyyy", CultureInfo.InvariantCulture),
            Header = $"{subject.Date.ToString("ddd MMM d", CultureInfo.InvariantCulture)} recap: {dayHeadline} · {trades.Count} {(trades.Count == 1 ? "trade" : "trades")} · {wins}W/{losses}L",
            Headline = dayHeadline, Tone = Math.Sign(net), Units = chosen, AvailableUnits = dayUnits,
            Values = new SocialPostedValues
            {
                NetPnl = net, RMultiple = rs.All(value => value is not null) ? rs.Sum(value => value!.Value) : null,
                Points = trades.Sum(trade => trade.AveragePoints), TradeCount = trades.Count, Wins = wins, Losses = losses
            },
            Alt = $"Line chart of the running result after each of {trades.Count} trades on {subject.Date.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)}, ending at {dayHeadline}. {wins} wins, {losses} losses.",
            LinkState = dayInSnapshot ? ShareLinkState.Ready : configured ? ShareLinkState.NotPublished : ShareLinkState.NotConfigured,
            LinkUrl = dayInSnapshot ? $"{published!.SiteUrl}?date={subject.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" : null,
            PendingLinkUrl = configured && !dayInSnapshot ? $"{site}?date={subject.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" : null,
            HasChart = true
        };
    }

    /// <summary>The generated card for a subject, or null when a trade has no bars to draw.</summary>
    public byte[]? RenderCard(ShareDraft draft)
    {
        var footer = _database.GetSocialOptions().CardFooter.Trim();
        if (draft.Trade is { } trade)
        {
            if (TryBars(trade) is not { Bars.Count: > 0 } bars) return null;
            var journal = _database.GetJournal(draft.Subject.JournalId)!;
            return TradeChartImageRenderer.Render(trade, bars.Bars, TimeZoneCatalog.Resolve(journal.TimeZone), bars.ResolvedInterval, draft.Title,
                new TradeChartImageRenderer.ShareCard(draft.Headline, draft.Tone, footer, HideQuantity: draft.Units != SocialUnits.Currency));
        }
        var currency = _database.GetJournal(draft.Subject.JournalId)!.Currency;
        var results = draft.DayTrades.Select(t => draft.Units switch
        {
            SocialUnits.R => RMultiple(draft.Subject.JournalId, t) ?? 0m,
            SocialUnits.Points => t.AveragePoints,
            _ => t.NetPnl
        }).ToArray();
        var stats = new List<string>
        {
            $"{draft.Values.TradeCount} {(draft.Values.TradeCount == 1 ? "trade" : "trades")}",
            $"{draft.Values.Wins}W / {draft.Values.Losses}L",
            $"{(draft.Values.TradeCount is > 0 ? (decimal)draft.Values.Wins!.Value / draft.Values.TradeCount.Value * 100m : 0m).ToString("0", CultureInfo.InvariantCulture)}% win rate"
        };
        return SocialCardRenderer.RenderDay(new(draft.Title, draft.Headline, draft.Tone, stats, results,
            value => Format(draft.Units, currency, value, value, value), footer));
    }

    /// <summary>The text for one platform: header, commentary, then the link, with the commentary shortened to fit.</summary>
    public static string ComposeText(string platform, int maxCharacters, string header, string commentary, string? link)
    {
        header = header.Trim();
        commentary = commentary.Trim();
        var tail = string.IsNullOrEmpty(link) ? "" : "\n\n" + link;
        string Build(string body) => body.Length == 0 ? header + tail : $"{header}\n\n{body}{tail}";
        var text = Build(commentary);
        if (Count(platform, text) <= maxCharacters) return text;
        var elements = TextElements(commentary);
        var low = 0;
        var high = elements.Count;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (Count(platform, Build(string.Concat(elements.Take(mid)).TrimEnd() + "…")) <= maxCharacters) low = mid; else high = mid - 1;
        }
        var shortened = low == 0 ? Build("") : Build(string.Concat(elements.Take(low)).TrimEnd() + "…");
        if (Count(platform, shortened) <= maxCharacters) return shortened;
        // Even the header doesn't fit: shorten it too, keeping the link.
        var headerElements = TextElements(header);
        while (headerElements.Count > 1 && Count(platform, string.Concat(headerElements).TrimEnd() + "…" + tail) > maxCharacters) headerElements.RemoveAt(headerElements.Count - 1);
        return string.Concat(headerElements).TrimEnd() + "…" + tail;
    }

    /// <summary>
    /// A post's length as the platform counts it. X weighs most non-Latin characters and emoji as two and every link as
    /// 23; Mastodon counts links as 23; Telegram counts UTF-16 code units; Bluesky and Threads count characters as written.
    /// </summary>
    public static int Count(string platform, string text)
    {
        var links = System.Text.RegularExpressions.Regex.Matches(text, @"https?://\S+");
        var withoutLinks = links.Count == 0 ? text : System.Text.RegularExpressions.Regex.Replace(text, @"https?://\S+", "");
        return platform switch
        {
            SocialPlatforms.X => TextElements(withoutLinks).Sum(XWeight) + links.Count * 23,
            SocialPlatforms.Mastodon => withoutLinks.EnumerateRunes().Count() + links.Count * 23,
            SocialPlatforms.Telegram => text.Length,
            _ => TextElements(text).Count
        };
    }

    private static int XWeight(string element)
    {
        var rune = element.EnumerateRunes().First().Value;
        return rune is <= 4351 or (>= 8192 and <= 8205) or (>= 8208 and <= 8223) or (>= 8242 and <= 8247) ? 1 : 2;
    }

    private static List<string> TextElements(string text)
    {
        var list = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) list.Add(enumerator.GetTextElement());
        return list;
    }

    // ---------------------------------------------------------------- sharing

    /// <summary>
    /// Shares a subject to the chosen platforms. API platforms post now; X (and any platform without a credential) gets
    /// an entry waiting for confirmation and a composer link to open. Each platform succeeds or fails on its own.
    /// </summary>
    public async Task<IReadOnlyList<ShareOutcome>> ShareAsync(ShareRequest request, CancellationToken cancellationToken)
    {
        if (request.Platforms.Count == 0) throw new InvalidOperationException("Choose at least one platform.");
        if (string.IsNullOrWhiteSpace(request.Header)) throw new InvalidOperationException("The first line of the post can't be empty.");
        if (request.Commentary.Length > 5000 || request.Platforms.Any(choice => choice.Commentary?.Length > 5000))
            throw new InvalidOperationException("Commentary is limited to 5,000 characters.");
        var draft = Draft(request.Subject, request.Units);
        if (request.PublishFirst && request.Platforms.Any(choice => choice.IncludeLink) && draft.LinkState == ShareLinkState.NotPublished)
        {
            // Check the built snapshot before it is sent, so a filter that leaves this out publishes nothing.
            var tradeId = draft.PublicTradeId;
            var tradeCount = draft.DayTrades.Count;
            var date = draft.Subject.Date;
            await _publishing.PublishNow(request.Subject.JournalId, request.PublishFilter, cancellationToken, snapshot =>
                (tradeId is not null ? PublishedIndex.From(snapshot).HasTrade(tradeId) : PublishedIndex.From(snapshot).HasDay(date, tradeCount)) ? null
                    : $"Nothing was published: the journal filter ({(request.PublishFilter is { IsActive: true } filter ? filter.Summary : "entire history")}) leaves out this {(tradeId is null ? "day's trades" : "trade")}. Change the filter or publish from Publishing.");
            draft = Draft(request.Subject, request.Units);
            if (draft.LinkState != ShareLinkState.Ready)
                throw new InvalidOperationException("The journal was published, but the public site still doesn't include this trade. Check the journal filter used for publishing.");
        }

        var (image, imageType) = Image(draft, request.Image);
        var options = _database.GetSocialOptions();
        string? publicImageUrl = null;
        var anyLink = draft.LinkUrl is not null && request.Platforms.Any(choice => choice.IncludeLink);
        var needsHostedImage = image is not null && request.Platforms.Any(choice => choice.Platform == SocialPlatforms.Threads && _database.GetSocialAccount(SocialPlatforms.Threads).UsesApi);
        string? hostingError = null;
        if (image is not null && (anyLink || needsHostedImage) && _publishing.Published(request.Subject.JournalId) is not null)
        {
            try
            {
                var hosted = await _publishing.UploadShareMedia(request.Subject.JournalId, Guid.NewGuid().ToString("N"),
                    new ShareMediaUpload(imageType!, image, draft.PublicTradeId, draft.Trade is null ? draft.Subject.Date : null, draft.Alt), cancellationToken);
                publicImageUrl = hosted.Url;
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException) { hostingError = ex.Message; }
        }

        var outcomes = new List<ShareOutcome>();
        foreach (var choice in request.Platforms.DistinctBy(choice => choice.Platform))
        {
            if (!SocialPlatforms.IsValid(choice.Platform)) continue;
            var account = _database.GetSocialAccount(choice.Platform);
            var link = choice.IncludeLink ? draft.LinkUrl : null;
            var text = ComposeText(choice.Platform, account.EffectiveMaxCharacters, request.Header, string.IsNullOrWhiteSpace(choice.Commentary) ? request.Commentary : choice.Commentary, link);
            var thread = choice.InThread ? DayThread(request.Subject.JournalId, choice.Platform, draft.Subject.Date) : null;
            var id = Guid.NewGuid();
            var post = new SocialPost
            {
                Id = id, JournalId = request.Subject.JournalId, Platform = choice.Platform, Kind = draft.Subject.Kind, ReviewKey = draft.Subject.ReviewKey,
                TradingDate = draft.Subject.Date, Method = account.UsesApi ? SocialPostMethods.Api : SocialPostMethods.Manual,
                Status = account.UsesApi ? SocialPostStatuses.Posting : SocialPostStatuses.Pending,
                Text = text, LinkUrl = link, ImageContentType = imageType, ImageAlt = image is null ? "" : draft.Alt, Units = draft.Units, Values = draft.Values,
                ThreadRootId = choice.InThread ? thread?.Root.Id ?? id : null, ParentId = thread?.Parent.Id,
                Error = choice.Platform == SocialPlatforms.Threads && account.UsesApi && image is not null && publicImageUrl is null
                    ? "Posted without the image: Threads needs the image hosted on the published public journal." + (hostingError is null ? "" : $" ({hostingError})")
                    : ""
            };
            post = _database.AddSocialPost(post, image);
            if (!account.UsesApi)
            {
                outcomes.Add(new(choice.Platform, post, SocialIntents.Compose(account, text, thread?.Parent.RemoteUrl), null));
                continue;
            }
            outcomes.Add(await PublishAsync(account, post, image, publicImageUrl, thread, options, cancellationToken));
        }
        return outcomes;
    }

    /// <summary>
    /// Posts a day as a thread on one API platform: the summary first (or as a reply when the day already has a thread),
    /// then each chosen trade as a reply in trading order. Stops at the first failure so the thread stays in order.
    /// </summary>
    public async Task<IReadOnlyList<ShareOutcome>> ShareDayThreadAsync(ShareRequest summary, IReadOnlyList<string> reviewKeys, CancellationToken cancellationToken)
    {
        var outcomes = new List<ShareOutcome>();
        var platforms = summary.Platforms.Where(choice => _database.GetSocialAccount(choice.Platform).UsesApi).Select(choice => choice with { InThread = true }).ToArray();
        if (platforms.Length == 0) throw new InvalidOperationException("Posting a whole day as a thread needs a platform connected in Settings → Social.");
        var first = await ShareAsync(summary with { Platforms = platforms }, cancellationToken);
        outcomes.AddRange(first);
        var live = first.Where(outcome => outcome.Post.IsLive).Select(outcome => outcome.Platform).ToHashSet(StringComparer.Ordinal);
        var journal = _database.GetJournal(summary.Subject.JournalId)!;
        var zone = TimeZoneCatalog.Resolve(journal.TimeZone);
        var ordered = DayTrades(summary.Subject.JournalId, summary.Subject.Date, zone).Where(trade => reviewKeys.Contains(trade.ReviewKey)).ToArray();
        foreach (var trade in ordered)
        {
            if (live.Count == 0) break;
            var subject = new ShareSubject(summary.Subject.JournalId, summary.Subject.Date, trade.ReviewKey);
            var draft = Draft(subject, summary.Units);
            var results = await ShareAsync(new ShareRequest(subject, summary.Units, draft.Header, "", draft.HasChart ? "chart" : "none",
                platforms.Where(choice => live.Contains(choice.Platform)).Select(choice => choice with { Commentary = null }).ToArray()), cancellationToken);
            outcomes.AddRange(results);
            foreach (var failed in results.Where(outcome => !outcome.Post.IsLive)) live.Remove(failed.Platform);
        }
        return outcomes;
    }

    /// <summary>A post still marked as sending after this long was interrupted (the app stopped mid-request) and can be tried again.</summary>
    public static readonly TimeSpan InterruptedAfter = TimeSpan.FromMinutes(10);

    /// <summary>True when a post can be tried again: it failed, or it was left sending by an interrupted attempt.</summary>
    public bool CanRetry(SocialPost post) => post.Method == SocialPostMethods.Api
        && (post.Status == SocialPostStatuses.Failed || post.Status == SocialPostStatuses.Posting && _time.GetUtcNow() - post.CreatedUtc > InterruptedAfter);

    /// <summary>
    /// Tries a failed API post again with the same text, image and thread position. The attempt is claimed first, so it
    /// runs once however often it is clicked, and the clients look for what an earlier attempt already posted before sending.
    /// </summary>
    public async Task<ShareOutcome> RetryAsync(Guid journalId, Guid postId, CancellationToken cancellationToken)
    {
        var post = _database.GetSocialPost(journalId, postId) ?? throw new InvalidOperationException("That post no longer exists.");
        if (!CanRetry(post)) throw new InvalidOperationException(post.Status == SocialPostStatuses.Posting
            ? "That post is still being sent. Wait for it to finish." : "Only failed posts can be tried again.");
        var account = _database.GetSocialAccount(post.Platform);
        if (!account.UsesApi) throw new InvalidOperationException($"Connect {SocialPlatforms.Label(post.Platform)} in Settings → Social to try again.");
        if (!_database.ClaimSocialPost(journalId, postId, post.Status)) throw new InvalidOperationException("That post is already being sent.");
        post = post with { Status = SocialPostStatuses.Posting };
        var image = _database.GetSocialPostImage(journalId, postId);
        var thread = post.ParentId is { } parentId && post.ThreadRootId is { } rootId
            && _database.GetSocialPost(journalId, parentId) is { IsLive: true } parent && _database.GetSocialPost(journalId, rootId) is { IsLive: true } root
            ? new DayThreadPosition(root, parent) : null;
        string? publicImageUrl = null;
        if (post.Platform == SocialPlatforms.Threads && image is { } hosted && _publishing.Published(journalId) is not null)
        {
            try
            {
                var result = await _publishing.UploadShareMedia(journalId, Guid.NewGuid().ToString("N"),
                    new ShareMediaUpload(hosted.ContentType, hosted.Content, null, null, post.ImageAlt), cancellationToken);
                publicImageUrl = result.Url;
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
            {
                // Nothing was sent to Threads; release the claim so the post can be tried again.
                _database.CompleteSocialPost(journalId, postId, SocialPostStatuses.Failed, error: ex.Message);
                throw;
            }
        }
        return await PublishAsync(account, post, image?.Content, publicImageUrl, thread, _database.GetSocialOptions(), cancellationToken, isRetry: true);
    }

    /// <summary>Records that a manually opened post went out, with its link when the trader pastes it.</summary>
    public SocialPost ConfirmManual(Guid journalId, Guid postId, string? url)
    {
        var post = _database.GetSocialPost(journalId, postId) ?? throw new InvalidOperationException("That post no longer exists.");
        var account = _database.GetSocialAccount(post.Platform);
        var trimmed = url?.Trim();
        if (!string.IsNullOrEmpty(trimmed) && !SocialIntents.LooksLikePost(account, trimmed))
            throw new InvalidOperationException($"That doesn't look like a link to a post on {SocialPlatforms.Label(post.Platform)}. Copy the post's link from its share menu, or leave it blank.");
        return _database.CompleteSocialPost(journalId, postId, SocialPostStatuses.Posted, remoteId: SocialIntents.XStatusId(trimmed) ?? trimmed ?? "",
                   remoteUrl: trimmed ?? "", postedUtc: _time.GetUtcNow())
               ?? throw new InvalidOperationException("That post was already confirmed or discarded.");
    }

    /// <summary>Marks a trade as not to be shared, so it leaves the share queue.</summary>
    public SocialPost Skip(Guid journalId, string reviewKey)
    {
        var trade = _database.GetTradeByReviewKey(journalId, reviewKey) ?? throw new InvalidOperationException("That trade no longer exists.");
        var journal = _database.GetJournal(journalId)!;
        return _database.AddSocialPost(new SocialPost
        {
            JournalId = journalId, Platform = "", Kind = SocialPostKinds.Trade, ReviewKey = reviewKey,
            TradingDate = JournalFilter.TradeDate(trade, journal.TimeZone), Method = SocialPostMethods.None, Status = SocialPostStatuses.Skipped,
            Values = TradeValues(journalId, trade)
        });
    }

    /// <summary>True when the trade or day now shows different numbers than the post did, for example after statement fees.</summary>
    public bool ChangedSincePosted(SocialPost post, SocialPostedValues current) =>
        post.Values.NetPnl != current.NetPnl || post.Values.RMultiple != current.RMultiple || post.Values.Points != current.Points
        || post.Values.TradeCount != current.TradeCount;

    /// <summary>The numbers a trade shows now, in the same shape a post stores.</summary>
    public SocialPostedValues CurrentValues(Guid journalId, Trade trade) => TradeValues(journalId, trade);

    private sealed record DayThreadPosition(SocialPost Root, SocialPost Parent);

    /// <summary>The day's live thread on a platform: its first post and its latest post, which the next reply answers.</summary>
    private DayThreadPosition? DayThread(Guid journalId, string platform, DateOnly date)
    {
        var posts = _database.GetSocialPostsForDay(journalId, date)
            .Where(post => post.Platform == platform && post.IsLive && post.ThreadRootId is not null).ToArray();
        var root = posts.FirstOrDefault(post => post.Id == post.ThreadRootId);
        if (root is null) return null;
        var parent = posts.Where(post => post.ThreadRootId == root.Id).OrderBy(post => post.PostedUtc).ThenBy(post => post.CreatedUtc).Last();
        return new(root, parent);
    }

    private async Task<ShareOutcome> PublishAsync(SocialAccount account, SocialPost post, byte[]? image, string? publicImageUrl, DayThreadPosition? thread,
        SocialOptions options, CancellationToken cancellationToken, bool isRetry = false)
    {
        try
        {
            account = await FreshCredential(account, cancellationToken);
            var visibility = thread is null ? "public" : options.MastodonReplyVisibility is "public" or "unlisted" or "private" ? options.MastodonReplyVisibility : "unlisted";
            var (width, height) = image is null ? (0, 0) : (TradeChartImageRenderer.Width, TradeChartImageRenderer.Height);
            var request = new SocialPublishRequest(post.Text, post.LinkUrl, image, post.ImageContentType, post.ImageAlt, publicImageUrl,
                thread is null ? null : new SocialReplyTarget(thread.Root.RemoteId, thread.Root.RemoteCid, thread.Parent.RemoteId, thread.Parent.RemoteCid),
                visibility, post.Id, width, height, post.CreatedUtc, isRetry, string.IsNullOrEmpty(post.RemoteId) ? null : post.RemoteId,
                pending => _database.NoteSocialPostRemoteId(post.JournalId, post.Id, pending));
            var result = await Client(account.Platform).PublishAsync(account, Unprotect(account), request, cancellationToken);
            var completed = _database.CompleteSocialPost(post.JournalId, post.Id, SocialPostStatuses.Posted, result.RemoteId, result.RemoteCid, result.Url,
                post.Error.Length > 0 ? post.Error : null, _time.GetUtcNow()) ?? post;
            return new(account.Platform, completed, null, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            var message = ex is TaskCanceledException ? $"{SocialPlatforms.Label(account.Platform)} didn't answer in time. Check the platform before trying again." : ex.Message;
            var failed = _database.CompleteSocialPost(post.JournalId, post.Id, SocialPostStatuses.Failed, error: message) ?? post;
            return new(account.Platform, failed, null, message);
        }
    }

    /// <summary>Threads tokens last 60 days; refresh one that is more than a day old so regular use never lets it lapse.</summary>
    private async Task<SocialAccount> FreshCredential(SocialAccount account, CancellationToken cancellationToken)
    {
        if (account.Platform != SocialPlatforms.Threads || account.CredentialRefreshedUtc is { } last && _time.GetUtcNow() - last < TimeSpan.FromDays(1)) return account;
        var secret = Unprotect(account);
        var refreshed = await Apply(account, secret, await Client(account.Platform).VerifyAsync(account, secret, cancellationToken));
        _database.SaveSocialAccount(refreshed);
        return refreshed;
    }

    private (byte[]? Content, string? ContentType) Image(ShareDraft draft, string choice)
    {
        if (choice == "chart") return RenderCard(draft) is { } card ? (card, "image/png") : (null, null);
        if (choice.StartsWith("attachment:", StringComparison.Ordinal) && draft.Trade is { } trade && Guid.TryParse(choice["attachment:".Length..], out var attachmentId))
        {
            var attachment = _reviews.GetAttachment(draft.Subject.JournalId, attachmentId);
            if (attachment is null || attachment.ReviewKey != trade.ReviewKey) throw new InvalidOperationException("That screenshot isn't attached to this trade.");
            if (!IsShareableAttachment(attachment.ContentType)) throw new InvalidOperationException("Only PNG, JPEG and WebP screenshots can be shared.");
            var path = _reviews.GetAttachmentPath(draft.Subject.JournalId, attachment) ?? throw new InvalidOperationException("That screenshot's file is missing.");
            var bytes = File.ReadAllBytes(path);
            var type = attachment.ContentType;
            if (type == "image/webp")
            {
                // Screenshots are stored as WebP, which the clipboard, the public site and some platforms don't take.
                using var converted = new MagickImage(bytes) { Format = MagickFormat.Png };
                (bytes, type) = (converted.ToByteArray(), "image/png");
            }
            return SocialCardRenderer.Fit(bytes, type, PublicationJson.MaxShareMediaBytes);
        }
        return (null, null);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Screenshot formats that can go out with a post. WebP is converted when the post is made.</summary>
    public static bool IsShareableAttachment(string contentType) => contentType is "image/png" or "image/jpeg" or "image/webp";

    private static bool IsCompleted(Trade trade) => trade.ExitUtc.HasValue && trade.Status.Equals("closed", StringComparison.OrdinalIgnoreCase);
    private static bool IsShort(Trade trade) => trade.Direction.Equals("Short", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<Trade> DayTrades(Guid journalId, DateOnly date, TimeZoneInfo zone) => _database.GetAllTrades(journalId)
        .Where(trade => IsCompleted(trade) && JournalFilter.TradeDate(trade, zone) == date)
        .OrderBy(trade => trade.ExitUtc).ThenBy(trade => trade.EntryUtc).ToArray();

    /// <summary>The trade's R multiple: the review's planned risk wins over the imported initial risk.</summary>
    private decimal? RMultiple(Guid journalId, Trade trade)
    {
        var planned = _database.GetTradeReview(journalId, trade.ReviewKey)?.PlannedRiskCurrency;
        if (planned is > 0m) return Math.Round(trade.NetPnl / planned.Value, 2);
        return trade.RMultiple is { } r ? Math.Round(r, 2) : null;
    }

    private SocialPostedValues TradeValues(Guid journalId, Trade trade) => new()
    {
        NetPnl = trade.NetPnl, RMultiple = RMultiple(journalId, trade), Points = trade.AveragePoints, Quantity = trade.Quantity,
        EntryUtc = trade.EntryUtc, ExitUtc = trade.ExitUtc, EntryPrice = trade.EntryPrice, ExitPrice = trade.ExitPrice
    };

    private BarQueryResult? TryBars(Trade trade)
    {
        try { return TradeBarQueries.GetTradeBarQuery(_database, trade, null); }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException) { return null; }
    }

    public static string Format(string units, string currency, decimal net, decimal? r, decimal points) => units switch
    {
        SocialUnits.R when r is { } value => SocialCardRenderer.Signed(value, "0.0#") + "R",
        SocialUnits.Points => SocialCardRenderer.Signed(points, "0.##") + " pts",
        _ => (net < 0 ? "-" : net > 0 ? "+" : "") + (currency.Equals("USD", StringComparison.OrdinalIgnoreCase) ? "$" : currency + " ")
             + Math.Abs(net).ToString("N2", CultureInfo.InvariantCulture)
    };

    private static string Local(DateTimeOffset utc, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(utc, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
    private static string Price(decimal value) => value.ToString("#,0.00######", CultureInfo.InvariantCulture);

    /// <summary>"ET", "CT" and so on for common US zones; otherwise the UTC offset.</summary>
    private static string ZoneAbbreviation(TimeZoneInfo zone, DateTimeOffset at)
    {
        var id = zone.Id;
        if (id is "America/New_York" or "Eastern Standard Time") return "ET";
        if (id is "America/Chicago" or "Central Standard Time") return "CT";
        if (id is "America/Denver" or "Mountain Standard Time") return "MT";
        if (id is "America/Los_Angeles" or "Pacific Standard Time") return "PT";
        if (id is "UTC" or "Etc/UTC") return "UTC";
        var offset = zone.GetUtcOffset(at);
        var builder = new StringBuilder("UTC").Append(offset < TimeSpan.Zero ? '-' : '+').Append(Math.Abs(offset.Hours));
        if (offset.Minutes != 0) builder.Append(':').Append(Math.Abs(offset.Minutes).ToString("00", CultureInfo.InvariantCulture));
        return builder.ToString();
    }
}
