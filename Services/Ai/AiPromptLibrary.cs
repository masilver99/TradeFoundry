using System.Globalization;
using System.Text.RegularExpressions;
using TradeFoundry.Core;
using TradeFoundry.Data;

namespace TradeFoundry.Services.Ai;

/// <summary>Values substituted into <c>{{placeholder}}</c> tokens when a prompt runs.</summary>
public sealed record AiPromptContext(DateOnly Date, string JournalName, string Currency, string TimeZone, int TradeCount,
    int LookbackSessions = 0, DateOnly? LastSession = null)
{
    public static AiPromptContext Sample { get; } = new(new DateOnly(2026, 7, 24), "Live futures", "USD", "America/New_York", 4, 5, new DateOnly(2026, 7, 23));
}

/// <summary>
/// Built-in and user-written review prompts. User prompts may be edited or archived freely: every run stores the exact
/// instructions it sent, so past reviews never change meaning. The evidence rules are always appended and cannot be removed.
/// </summary>
public sealed partial class AiPromptLibrary(TradeFoundryDb database)
{
    public const int MaxNameLength = 80;
    public const int MaxDescriptionLength = 240;
    public const int MaxBodyLength = 8000;
    public const string UserPrefix = "user:";

    private static readonly IReadOnlyDictionary<string, string> CommonPlaceholders = new Dictionary<string, string>
    {
        ["date"] = "The trading day, for example 2026-07-24",
        ["weekday"] = "The day of the week, for example Friday",
        ["journal"] = "The journal's name",
        ["currency"] = "The journal's currency",
        ["timezone"] = "The journal's time zone",
    };

    /// <summary>Day review placeholders.</summary>
    public static IReadOnlyDictionary<string, string> Placeholders { get; } = new Dictionary<string, string>(CommonPlaceholders)
    {
        ["trade_count"] = "Number of trades on the day",
    };

    /// <summary>Next-day brief placeholders. <c>date</c> is the session the brief prepares for.</summary>
    public static IReadOnlyDictionary<string, string> NextDayPlaceholders { get; } = new Dictionary<string, string>(CommonPlaceholders)
    {
        ["date"] = "The session the brief prepares for, for example 2026-07-24",
        ["trade_count"] = "Number of trades in the sessions looked back on",
        ["lookback_sessions"] = "How many recent sessions the brief looks back on",
        ["last_session"] = "The most recent session before the brief's date",
    };

    public static IReadOnlyDictionary<string, string> PlaceholdersFor(string scope) => scope == AiRunScopes.NextDay ? NextDayPlaceholders : Placeholders;

    private static string DefaultPromptSetting(string scope) => $"ai_default_{scope}_prompt";

    private static IReadOnlyList<AiReviewPrompt> BuiltIns(string scope) =>
        scope == AiRunScopes.NextDay ? NextDayBriefPrompts.Prompts : AiReviewPrompts.DayReviewPrompts;

    private static AiReviewPrompt BuiltInDefault(string scope) =>
        scope == AiRunScopes.NextDay ? NextDayBriefPrompts.DefaultBrief : AiReviewPrompts.DefaultDayReview;

    public IReadOnlyList<AiReviewPrompt> List(string scope = AiRunScopes.Day) =>
        [.. BuiltIns(scope), .. database.GetAiPrompts().Where(p => p.Scope == scope).Select(ToPrompt)];

    public AiReviewPrompt? Find(string? id, string scope = AiRunScopes.Day)
    {
        if (BuiltIns(scope).FirstOrDefault(p => p.Id == id) is { } builtIn) return builtIn;
        return TryParseUserId(id, out var guid) && database.GetAiPrompt(guid) is { Archived: false } record && record.Scope == scope ? ToPrompt(record) : null;
    }

    /// <summary>The scope a stored prompt id belongs to, or null when it doesn't exist.</summary>
    public string? ScopeOf(string? id)
    {
        if (AiReviewPrompts.DayReviewPrompts.Any(p => p.Id == id)) return AiRunScopes.Day;
        if (NextDayBriefPrompts.Prompts.Any(p => p.Id == id)) return AiRunScopes.NextDay;
        return TryParseUserId(id, out var guid) && database.GetAiPrompt(guid) is { Archived: false } record ? record.Scope : null;
    }

    public AiReviewPrompt GetDefault(string scope = AiRunScopes.Day) =>
        Find(database.GetAppSetting(DefaultPromptSetting(scope)), scope) ?? BuiltInDefault(scope);

    public void SetDefault(string id, string scope = AiRunScopes.Day)
    {
        var prompt = Find(id, scope) ?? throw new InvalidOperationException("That prompt no longer exists.");
        database.SetAppSetting(DefaultPromptSetting(scope), prompt.BuiltIn && prompt.Id == BuiltInDefault(scope).Id ? null : prompt.Id);
    }

    public AiReviewPrompt Create(string name, string? description, string body, string scope = AiRunScopes.Day) =>
        Save(Guid.NewGuid(), name, description, body, scope, created: true);

    public AiReviewPrompt Update(string id, string name, string? description, string body)
    {
        if (!TryParseUserId(id, out var guid) || database.GetAiPrompt(guid) is not { Archived: false } record)
            throw new InvalidOperationException("Built-in prompts can't be edited. Duplicate it to make your own version.");
        return Save(guid, name, description, body, record.Scope, created: false);
    }

    public AiReviewPrompt Duplicate(string id)
    {
        var scope = ScopeOf(id) ?? throw new InvalidOperationException("That prompt no longer exists.");
        var source = Find(id, scope) ?? throw new InvalidOperationException("That prompt no longer exists.");
        var name = source.Name.Length + 7 > MaxNameLength ? source.Name[..(MaxNameLength - 7)] : source.Name;
        return Create($"{name} (copy)", source.Description, source.Body, scope);
    }

    /// <summary>Archives a user prompt; past runs keep their own copy of its instructions.</summary>
    public void Archive(string id)
    {
        if (!TryParseUserId(id, out var guid) || database.GetAiPrompt(guid) is not { } record)
            throw new InvalidOperationException("Built-in prompts can't be removed.");
        database.SaveAiPrompt(new AiPromptRecord
        {
            Id = record.Id, Name = record.Name, Description = record.Description, Body = record.Body, Scope = record.Scope,
            Archived = true, CreatedUtc = record.CreatedUtc, UpdatedUtc = DateTimeOffset.UtcNow,
        });
        if (database.GetAppSetting(DefaultPromptSetting(record.Scope)) == id) database.SetAppSetting(DefaultPromptSetting(record.Scope), null);
    }

    /// <summary>Replaces known placeholders; unknown ones are left as written.</summary>
    public static string Render(string? body, AiPromptContext context) => PlaceholderPattern().Replace(body ?? string.Empty, match =>
        match.Groups[1].Value.ToLowerInvariant() switch
        {
            "date" => context.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "weekday" => context.Date.DayOfWeek.ToString(),
            "journal" => context.JournalName,
            "currency" => context.Currency,
            "timezone" => context.TimeZone,
            "trade_count" => context.TradeCount.ToString(CultureInfo.InvariantCulture),
            "lookback_sessions" => context.LookbackSessions.ToString(CultureInfo.InvariantCulture),
            "last_session" => context.LastSession?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "none",
            _ => match.Value,
        });

    public static IReadOnlyList<string> UnknownPlaceholders(string? body, string scope = AiRunScopes.Day) => body is null ? [] :
        PlaceholderPattern().Matches(body).Select(m => m.Groups[1].Value).Where(name => !PlaceholdersFor(scope).ContainsKey(name.ToLowerInvariant()))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static IReadOnlyList<string> Validate(string? name, string? description, string? body)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(name)) errors.Add("Give the prompt a name.");
        else if (name.Trim().Length > MaxNameLength) errors.Add($"Keep the name under {MaxNameLength} characters.");
        if ((description?.Trim().Length ?? 0) > MaxDescriptionLength) errors.Add($"Keep the description under {MaxDescriptionLength} characters.");
        if (string.IsNullOrWhiteSpace(body)) errors.Add("Write the prompt's instructions.");
        else if (body.Trim().Length > MaxBodyLength) errors.Add($"Keep the instructions under {MaxBodyLength:N0} characters.");
        return errors;
    }

    private AiReviewPrompt Save(Guid id, string name, string? description, string body, string scope, bool created)
    {
        var errors = Validate(name, description, body);
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
        var now = DateTimeOffset.UtcNow;
        var existing = created ? null : database.GetAiPrompt(id);
        var record = new AiPromptRecord
        {
            Id = id, Name = name.Trim(), Description = description?.Trim() ?? string.Empty, Body = body.Trim().ReplaceLineEndings("\n"),
            Scope = scope, CreatedUtc = existing?.CreatedUtc ?? now, UpdatedUtc = now,
        };
        database.SaveAiPrompt(record);
        return ToPrompt(record);
    }

    private static AiReviewPrompt ToPrompt(AiPromptRecord record) =>
        new($"{UserPrefix}{record.Id:D}", record.Name, record.Description, record.Body, BuiltIn: false);

    private static bool TryParseUserId(string? id, out Guid guid)
    {
        guid = Guid.Empty;
        return id is not null && id.StartsWith(UserPrefix, StringComparison.Ordinal) && Guid.TryParse(id[UserPrefix.Length..], out guid);
    }

    [GeneratedRegex(@"\{\{\s*([A-Za-z_][A-Za-z0-9_]*)\s*\}\}")]
    private static partial Regex PlaceholderPattern();
}
