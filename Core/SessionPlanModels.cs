using System.Globalization;
using System.Text.Json.Serialization;

namespace TradeFoundry.Core;

/// <summary>One if-then rule the trader commits to for a session.</summary>
public sealed record SessionPlanRule(
    [property: JsonPropertyName("if")] string If,
    [property: JsonPropertyName("then")] string Then);

public static class SessionExperimentResults
{
    public const string Followed = "followed";
    public const string Partly = "partly";
    public const string NotFollowed = "not_followed";

    public static bool IsValid(string? value) => value is null or Followed or Partly or NotFollowed;

    public static string Label(string? value) => value switch
    {
        Followed => "Followed",
        Partly => "Partly",
        NotFollowed => "Not followed",
        _ => "Not recorded",
    };
}

/// <summary>
/// The trader's plan for one session, usually accepted from a next-day brief. User data, revisioned like the day rating;
/// every save is recorded in <c>session_plan_history</c>.
/// </summary>
public sealed class SessionPlan
{
    public const int MaxFocusLength = 200;
    public const int MaxRules = 5;
    public const int MaxRulePartLength = 200;
    public const int MaxExperimentLength = 400;
    public const int MaxNoteLength = 1000;
    public const int MaxTradesLimit = 50;

    public Guid JournalId { get; init; }
    public DateOnly Date { get; init; }
    public int Revision { get; init; }
    public Guid? SourceRunId { get; init; }
    public string Focus { get; init; } = string.Empty;
    public IReadOnlyList<SessionPlanRule> Rules { get; init; } = Array.Empty<SessionPlanRule>();
    public decimal? MaxLoss { get; init; }
    public int? MaxTrades { get; init; }
    /// <summary>Local time, <c>HH:mm</c>, after which no new entries are planned. Null when there is none.</summary>
    public TimeOnly? StopTime { get; init; }
    public string Experiment { get; init; } = string.Empty;
    public string SuccessMeasure { get; init; } = string.Empty;
    public string? ExperimentResult { get; init; }
    public string ExperimentNote { get; init; } = string.Empty;
    public DateTimeOffset? AcceptedUtc { get; init; }
    public DateTimeOffset? UpdatedUtc { get; init; }

    public bool Exists => Revision > 0;

    public bool HasContent => !string.IsNullOrWhiteSpace(Focus) || Rules.Count > 0 || MaxLoss.HasValue || MaxTrades.HasValue
        || StopTime.HasValue || !string.IsNullOrWhiteSpace(Experiment);

    public string StopTimeText => StopTime?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? string.Empty;
}

/// <summary>What the trader is saving: everything but the experiment result, which has its own save.</summary>
public sealed record SessionPlanDraft(
    string? Focus,
    IReadOnlyList<SessionPlanRule> Rules,
    decimal? MaxLoss,
    int? MaxTrades,
    TimeOnly? StopTime,
    string? Experiment,
    string? SuccessMeasure,
    Guid? SourceRunId);

public sealed record SessionPlanHistoryEntry(int Revision, string Action, DateTimeOffset CreatedUtc);

public sealed record SessionPlanSaveResult(SessionPlan Plan, bool Conflict);
