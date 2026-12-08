namespace TradeFoundry.Core;

/// <summary>The social platforms a trade or day can be shared to.</summary>
public static class SocialPlatforms
{
    public const string X = "x";
    public const string Bluesky = "bluesky";
    public const string Mastodon = "mastodon";
    public const string Threads = "threads";
    public const string Telegram = "telegram";

    public static readonly IReadOnlyList<string> All = [X, Bluesky, Mastodon, Threads, Telegram];

    public static bool IsValid(string? platform) => platform is X or Bluesky or Mastodon or Threads or Telegram;

    public static string Label(string platform) => platform switch
    {
        X => "X",
        Bluesky => "Bluesky",
        Mastodon => "Mastodon",
        Threads => "Threads",
        Telegram => "Telegram",
        _ => platform
    };

    /// <summary>X is shared by hand (copy and open), so its API and per-post fees are never used.</summary>
    public static bool SupportsApi(string platform) => platform is Bluesky or Mastodon or Threads or Telegram;

    /// <summary>
    /// The platform's default post length. Mastodon servers can allow more; the account records the server's limit.
    /// Telegram allows 4,096 characters in a message but 1,024 in an image caption, and posts usually carry the chart.
    /// </summary>
    public static int DefaultMaxCharacters(string platform) => platform switch
    {
        X => 280,
        Bluesky => 300,
        Telegram => 1024,
        _ => 500
    };
}

public static class SocialLinkPolicies
{
    public const string Never = "never";
    public const string Summary = "summary";
    public const string Always = "always";

    public static bool IsValid(string? value) => value is Never or Summary or Always;

    public static string Default(string platform) => platform == SocialPlatforms.X ? Summary : Always;
}

/// <summary>How a shared result is expressed. Many traders show R or points instead of their dollar size.</summary>
public static class SocialUnits
{
    public const string Currency = "currency";
    public const string R = "r";
    public const string Points = "points";

    public static bool IsValid(string? value) => value is Currency or R or Points;

    public static string Label(string value) => value switch
    {
        R => "R multiple",
        Points => "Points",
        _ => "Currency"
    };
}

public static class SocialPostKinds
{
    public const string Trade = "trade";
    public const string Day = "day";
}

public static class SocialPostMethods
{
    /// <summary>Posted by TradeFoundry through the platform's API.</summary>
    public const string Api = "api";
    /// <summary>Copied and opened in the platform; the trader posts it and confirms.</summary>
    public const string Manual = "manual";
    /// <summary>A trade the trader chose not to share; no platform.</summary>
    public const string None = "none";
}

public static class SocialPostStatuses
{
    /// <summary>Opened in the platform by hand and not yet confirmed as posted.</summary>
    public const string Pending = "pending";
    /// <summary>An API request is in flight, or was interrupted before an answer.</summary>
    public const string Posting = "posting";
    public const string Posted = "posted";
    public const string Failed = "failed";
    /// <summary>The trader chose not to share this trade.</summary>
    public const string Skipped = "skipped";
    /// <summary>A posted entry the trader deleted on the platform, or no longer wants tracked as live.</summary>
    public const string Removed = "removed";
}

/// <summary>A platform the trader shares to. One per platform for the whole installation.</summary>
/// <param name="Handle">Telegram: the channel or chat the bot posts to (@channelname or a numeric chat id).</param>
/// <param name="Server">Mastodon: the server's base URL. Bluesky: the account's service (https://bsky.social by default).</param>
/// <param name="ProtectedCredential">Bluesky app password, Mastodon access token, Threads access token or Telegram bot token, protected with Data Protection. Never backed up.</param>
/// <param name="RemoteUserId">The account's id on the platform, learned when the credential is checked (Bluesky DID, Threads user id, Telegram chat id).</param>
/// <param name="MaxCharacters">The server's post length, when it reports one (Mastodon).</param>
public sealed record SocialAccount(
    string Platform,
    bool Enabled = false,
    string Handle = "",
    string Server = "",
    string ProtectedCredential = "",
    DateTimeOffset? CredentialExpiresUtc = null,
    DateTimeOffset? CredentialRefreshedUtc = null,
    string RemoteUserId = "",
    int? MaxCharacters = null,
    string LinkPolicy = "",
    DateTimeOffset? UpdatedUtc = null)
{
    public bool HasCredential => !string.IsNullOrEmpty(ProtectedCredential);
    public bool UsesApi => Enabled && HasCredential && SocialPlatforms.SupportsApi(Platform);
    public int EffectiveMaxCharacters => MaxCharacters is > 0 ? MaxCharacters.Value : SocialPlatforms.DefaultMaxCharacters(Platform);
    public string EffectiveLinkPolicy => SocialLinkPolicies.IsValid(LinkPolicy) ? LinkPolicy : SocialLinkPolicies.Default(Platform);

    /// <summary>
    /// An unconfigured platform. Copy &amp; open needs no setup, so it starts on, except Mastodon, which needs a server, and
    /// Telegram, which was added later and stays out of existing share forms until it's turned on.
    /// </summary>
    public static SocialAccount Empty(string platform) => new(platform, Enabled: platform is not (SocialPlatforms.Mastodon or SocialPlatforms.Telegram), LinkPolicy: SocialLinkPolicies.Default(platform),
        Server: platform == SocialPlatforms.Bluesky ? "https://bsky.social" : "");
}

/// <summary>Installation-wide sharing preferences.</summary>
/// <param name="Units">The default way results are shown in posts and cards.</param>
/// <param name="CardFooter">Text printed in the corner of chart cards, such as a handle or site name.</param>
/// <param name="MastodonReplyVisibility">Visibility of replies in a Mastodon day thread; "unlisted" keeps a long recap out of followers' timelines.</param>
public sealed record SocialOptions(string Units = SocialUnits.Currency, string CardFooter = "", string MastodonReplyVisibility = "unlisted");

/// <summary>The numbers a post showed when it was posted, so later changes (such as statement fees) can be flagged.</summary>
public sealed record SocialPostedValues
{
    public decimal NetPnl { get; init; }
    public decimal? RMultiple { get; init; }
    public decimal? Points { get; init; }
    public int? Quantity { get; init; }
    public DateTimeOffset? EntryUtc { get; init; }
    public DateTimeOffset? ExitUtc { get; init; }
    public decimal? EntryPrice { get; init; }
    public decimal? ExitPrice { get; init; }
    public int? TradeCount { get; init; }
    public int? Wins { get; init; }
    public int? Losses { get; init; }
}

/// <summary>
/// One post on one platform, or a skipped trade. Rows are append-only records of what went out: once posted, only the
/// status can change (to removed). A correction is a new post.
/// </summary>
public sealed record SocialPost
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid JournalId { get; init; }
    /// <summary>Empty for a skipped trade.</summary>
    public string Platform { get; init; } = "";
    public string Kind { get; init; } = SocialPostKinds.Trade;
    public string? ReviewKey { get; init; }
    public DateOnly TradingDate { get; init; }
    public string Method { get; init; } = SocialPostMethods.Manual;
    public string Status { get; init; } = SocialPostStatuses.Pending;
    public string Text { get; init; } = "";
    public string? LinkUrl { get; init; }
    public string? ImageContentType { get; init; }
    public string ImageAlt { get; init; } = "";
    public string Units { get; init; } = SocialUnits.Currency;
    public SocialPostedValues Values { get; init; } = new();
    /// <summary>The local id of the day thread's first post; equal to <see cref="Id"/> for that first post. Null for a standalone post.</summary>
    public Guid? ThreadRootId { get; init; }
    /// <summary>The local id of the post this one replies to.</summary>
    public Guid? ParentId { get; init; }
    public string RemoteId { get; init; } = "";
    /// <summary>Bluesky's content id, needed to reply to the post.</summary>
    public string RemoteCid { get; init; } = "";
    public string RemoteUrl { get; init; } = "";
    public string Error { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset? PostedUtc { get; init; }

    public bool IsLive => Status == SocialPostStatuses.Posted;
}
