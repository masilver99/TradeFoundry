using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TradeFoundry.Core;

namespace TradeFoundry.Services.Ai;

/// <summary>Built-in next-day brief prompts, the rules every brief must follow, and its structured output contract.</summary>
public static class NextDayBriefPrompts
{
    public const string SchemaName = "next_day_brief";

    public static readonly AiReviewPrompt DefaultBrief = new(
        "builtin:next-day:v1",
        "Balanced next-day brief",
        "What worked lately, what to watch for, your history in tomorrow's conditions, if-then rules, guardrails, and one experiment.",
        """
        You are an experienced trading coach preparing a trader for their next session on {{date}} ({{weekday}}). Use their recent sessions, their long-run baseline, and the conditions listed to decide what matters most tomorrow.

        Lead with the single most important focus. Prefer a few specific, well-supported points over many general ones. Write to the trader in the second person, plainly and briefly: they will read this right before trading.
        """.ReplaceLineEndings("\n"),
        BuiltIn: true);

    public static IReadOnlyList<AiReviewPrompt> Prompts { get; } = [DefaultBrief];

    /// <summary>Rules appended to every brief prompt after the evidence boundary. They cannot be removed.</summary>
    public static readonly string Rules = """
        Brief rules (always apply):
        - The brief prepares the trader for the target session. The evidence covers only sessions before that date.
        - Every item must cite at least one evidence id from the bundle: a review key (tfrk_...), a session date (YYYY-MM-DD), or a signal: or cohort: id.
        - Use the reliability given for each cohort. Never draw a conclusion from a cohort marked too_small, and call a weak cohort weak.
        - Market base rates are historical frequencies, not a forecast. Do not predict direction, levels, or price.
        - Guardrails must be equal to or tighter than the trader's rules in the bundle. Give the reason for any tightening. Leave a guardrail null when the evidence does not call for one and the trader has no rule.
        - Give at most three things that worked, three watch-outs, and three if-then rules. Prefer behavior the trader controls over P&L targets.
        - If an experiment is open and has run on fewer than three sessions, carry it over unless the evidence shows it hurts.
        - Avoid repeating advice the trader marked not useful unless new evidence supports it.
        """.ReplaceLineEndings("\n");

    public static string BuildInstructions(AiReviewPrompt prompt, string? extraInstruction, AiPromptContext context)
    {
        var text = new StringBuilder(AiPromptLibrary.Render(prompt.Body, context).Trim());
        text.Append("\n\n").Append(AiReviewPrompts.Boundary.Trim()).Append("\n\n").Append(Rules.Trim());
        if (!string.IsNullOrWhiteSpace(extraInstruction))
            text.Append("\n\nThe trader asked you to pay particular attention to the following for this brief:\n").Append(extraInstruction.Trim());
        text.Append("\n\nRespond only with JSON that matches the provided schema. Use an empty array, an empty string, or null when you have nothing to report for a field.");
        return text.ToString();
    }

    /// <summary>Strict-mode JSON schema. List lengths are capped when the brief is read, not here.</summary>
    public static JsonNode Schema() => JsonNode.Parse("""
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["headline", "last_experiment_check", "worked_recently", "watch_outs", "conditions", "setups", "if_then_rules", "guardrails", "experiment", "missing_evidence"],
          "properties": {
            "headline": { "type": "string", "description": "One sentence: the single most important focus for the session." },
            "last_experiment_check": {
              "type": "object",
              "additionalProperties": false,
              "required": ["status", "note"],
              "properties": {
                "status": { "type": "string", "enum": ["none", "followed", "partly", "not_followed", "unknown"] },
                "note": { "type": "string" }
              }
            },
            "worked_recently": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["observation", "evidence"],
                "properties": {
                  "observation": { "type": "string" },
                  "evidence": { "type": "array", "items": { "type": "string" } }
                }
              }
            },
            "watch_outs": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["observation", "trigger", "evidence"],
                "properties": {
                  "observation": { "type": "string" },
                  "trigger": { "type": "string", "description": "The situation in the session that should make the trader think of this." },
                  "evidence": { "type": "array", "items": { "type": "string" } }
                }
              }
            },
            "conditions": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["condition", "history", "reliability", "evidence"],
                "properties": {
                  "condition": { "type": "string" },
                  "history": { "type": "string", "description": "What the trader's own history under this condition says, with its sample size." },
                  "reliability": { "type": "string", "enum": ["usable", "weak", "too_small"] },
                  "evidence": { "type": "array", "items": { "type": "string" } }
                }
              }
            },
            "setups": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["setup", "stance", "reason", "evidence"],
                "properties": {
                  "setup": { "type": "string" },
                  "stance": { "type": "string", "enum": ["favor", "normal", "caution"] },
                  "reason": { "type": "string" },
                  "evidence": { "type": "array", "items": { "type": "string" } }
                }
              }
            },
            "if_then_rules": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["if", "then", "why"],
                "properties": {
                  "if": { "type": "string" },
                  "then": { "type": "string" },
                  "why": { "type": "string" }
                }
              }
            },
            "guardrails": {
              "type": "object",
              "additionalProperties": false,
              "required": ["max_loss", "max_trades", "stop_time", "reason"],
              "properties": {
                "max_loss": { "type": ["number", "null"], "description": "Largest realized loss for the session, as a positive amount." },
                "max_trades": { "type": ["integer", "null"] },
                "stop_time": { "type": "string", "description": "Local HH:mm after which to take no new entries, or empty." },
                "reason": { "type": "string" }
              }
            },
            "experiment": {
              "type": "object",
              "additionalProperties": false,
              "required": ["experiment", "rationale", "success_measure", "carried_over"],
              "properties": {
                "experiment": { "type": "string" },
                "rationale": { "type": "string" },
                "success_measure": { "type": "string" },
                "carried_over": { "type": "boolean" }
              }
            },
            "missing_evidence": { "type": "array", "items": { "type": "string" } }
          }
        }
        """)!;
}

public sealed record BriefExperimentCheck(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("note")] string Note);

public sealed record BriefObservation(
    [property: JsonPropertyName("observation")] string Observation,
    [property: JsonPropertyName("evidence")] IReadOnlyList<string>? Evidence);

public sealed record BriefWatchOut(
    [property: JsonPropertyName("observation")] string Observation,
    [property: JsonPropertyName("trigger")] string Trigger,
    [property: JsonPropertyName("evidence")] IReadOnlyList<string>? Evidence);

public sealed record BriefCondition(
    [property: JsonPropertyName("condition")] string Condition,
    [property: JsonPropertyName("history")] string History,
    [property: JsonPropertyName("reliability")] string Reliability,
    [property: JsonPropertyName("evidence")] IReadOnlyList<string>? Evidence);

public sealed record BriefSetup(
    [property: JsonPropertyName("setup")] string Setup,
    [property: JsonPropertyName("stance")] string Stance,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("evidence")] IReadOnlyList<string>? Evidence);

public sealed record BriefRule(
    [property: JsonPropertyName("if")] string If,
    [property: JsonPropertyName("then")] string Then,
    [property: JsonPropertyName("why")] string Why);

public sealed record BriefGuardrails(
    [property: JsonPropertyName("max_loss")] decimal? MaxLoss,
    [property: JsonPropertyName("max_trades")] int? MaxTrades,
    [property: JsonPropertyName("stop_time")] string? StopTime,
    [property: JsonPropertyName("reason")] string? Reason);

public sealed record BriefExperiment(
    [property: JsonPropertyName("experiment")] string Experiment,
    [property: JsonPropertyName("rationale")] string Rationale,
    [property: JsonPropertyName("success_measure")] string SuccessMeasure,
    [property: JsonPropertyName("carried_over")] bool CarriedOver);

/// <summary>A next-day brief as the model returned it. Stored text never changes; <see cref="Normalize"/> builds what the page shows.</summary>
public sealed record NextDayBriefOutput(
    [property: JsonPropertyName("headline")] string Headline,
    [property: JsonPropertyName("last_experiment_check")] BriefExperimentCheck? LastExperimentCheck,
    [property: JsonPropertyName("worked_recently")] IReadOnlyList<BriefObservation>? WorkedRecently,
    [property: JsonPropertyName("watch_outs")] IReadOnlyList<BriefWatchOut>? WatchOuts,
    [property: JsonPropertyName("conditions")] IReadOnlyList<BriefCondition>? Conditions,
    [property: JsonPropertyName("setups")] IReadOnlyList<BriefSetup>? Setups,
    [property: JsonPropertyName("if_then_rules")] IReadOnlyList<BriefRule>? IfThenRules,
    [property: JsonPropertyName("guardrails")] BriefGuardrails? Guardrails,
    [property: JsonPropertyName("experiment")] BriefExperiment? Experiment,
    [property: JsonPropertyName("missing_evidence")] IReadOnlyList<string>? MissingEvidence)
{
    public const int MaxShortList = 3;
    public const int MaxLongList = 5;

    public static NextDayBriefOutput? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            var output = JsonSerializer.Deserialize<NextDayBriefOutput>(text);
            return output is { Headline: not null } ? output : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// What the page shows: lists capped, citations checked against the manifest, cohort reliability taken from the
    /// numbers rather than the model, and guardrails held to the trader's rules as they were when the brief ran.
    /// </summary>
    public NextDayBriefView Normalize(NextDayBriefManifest manifest)
    {
        BriefCitation[] Cite(IReadOnlyList<string>? evidence) => (evidence ?? []).Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim()).Distinct().Select(manifest.Cite).ToArray();

        var conditions = (Conditions ?? []).Take(MaxLongList).Select(condition =>
        {
            var citations = Cite(condition.Evidence);
            var reliability = condition.Reliability;
            foreach (var citation in citations)
            {
                if (citation.Cohort is { } cohort && CohortReliability.Rank(cohort.Reliability) < CohortReliability.Rank(reliability))
                    reliability = cohort.Reliability;
            }
            return new BriefConditionView(condition.Condition ?? string.Empty, condition.History ?? string.Empty, reliability ?? CohortReliability.TooSmall,
                reliability != condition.Reliability, citations);
        }).ToArray();

        var rules = manifest.RulesSnapshot;
        decimal? maxLoss = Guardrails?.MaxLoss is > 0m ? Guardrails.MaxLoss : null;
        var clamped = false;
        if (maxLoss is { } loss && rules.MaxDailyLoss is { } rule && loss > rule)
        {
            maxLoss = rule;
            clamped = true;
        }
        int? maxTrades = Guardrails?.MaxTrades is > 0 ? Guardrails.MaxTrades : null;
        TimeOnly? stopTime = TimeOnly.TryParseExact(Guardrails?.StopTime?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stop) ? stop : null;

        return new NextDayBriefView
        {
            Headline = Headline.Trim(),
            ExperimentStatus = LastExperimentCheck?.Status ?? "none",
            ExperimentNote = LastExperimentCheck?.Note ?? string.Empty,
            WorkedRecently = (WorkedRecently ?? []).Take(MaxShortList).Select((item, index) => new BriefItemView($"worked_recently/{index}", item.Observation ?? string.Empty, null, Cite(item.Evidence))).ToArray(),
            WatchOuts = (WatchOuts ?? []).Take(MaxShortList).Select((item, index) => new BriefItemView($"watch_outs/{index}", item.Observation ?? string.Empty, item.Trigger, Cite(item.Evidence))).ToArray(),
            Conditions = conditions,
            Setups = (Setups ?? []).Take(MaxLongList).Select(item => new BriefSetupView(item.Setup ?? string.Empty, item.Stance ?? "normal", item.Reason ?? string.Empty, Cite(item.Evidence))).ToArray(),
            Rules = (IfThenRules ?? []).Take(MaxShortList).Where(rule => !string.IsNullOrWhiteSpace(rule.If) && !string.IsNullOrWhiteSpace(rule.Then)).ToArray(),
            MaxLoss = maxLoss,
            MaxLossClamped = clamped,
            MaxLossRule = rules.MaxDailyLoss,
            MaxTrades = maxTrades,
            StopTime = stopTime,
            GuardrailReason = Guardrails?.Reason ?? string.Empty,
            Experiment = Experiment is { Experiment: { Length: > 0 } } ? Experiment : null,
            MissingEvidence = (MissingEvidence ?? []).Where(item => !string.IsNullOrWhiteSpace(item)).ToArray(),
        };
    }
}

public sealed record BriefCitation(string Id, string Kind, string Label, string? Detail, DateOnly? Date, NextDayBriefManifestCohort? Cohort)
{
    public bool Known => Kind != "unknown";
}

public sealed record BriefItemView(string Item, string Text, string? Trigger, IReadOnlyList<BriefCitation> Citations)
{
    public bool Uncited => !Citations.Any(c => c.Known);
}

public sealed record BriefConditionView(string Condition, string History, string Reliability, bool Downgraded, IReadOnlyList<BriefCitation> Citations)
{
    public bool Uncited => !Citations.Any(c => c.Known);
}

public sealed record BriefSetupView(string Setup, string Stance, string Reason, IReadOnlyList<BriefCitation> Citations)
{
    public bool Uncited => !Citations.Any(c => c.Known);
}

public sealed record NextDayBriefView
{
    public string Headline { get; init; } = string.Empty;
    public string ExperimentStatus { get; init; } = "none";
    public string ExperimentNote { get; init; } = string.Empty;
    public IReadOnlyList<BriefItemView> WorkedRecently { get; init; } = [];
    public IReadOnlyList<BriefItemView> WatchOuts { get; init; } = [];
    public IReadOnlyList<BriefConditionView> Conditions { get; init; } = [];
    public IReadOnlyList<BriefSetupView> Setups { get; init; } = [];
    public IReadOnlyList<BriefRule> Rules { get; init; } = [];
    public decimal? MaxLoss { get; init; }
    public bool MaxLossClamped { get; init; }
    public decimal? MaxLossRule { get; init; }
    public int? MaxTrades { get; init; }
    public TimeOnly? StopTime { get; init; }
    public string GuardrailReason { get; init; } = string.Empty;
    public BriefExperiment? Experiment { get; init; }
    public IReadOnlyList<string> MissingEvidence { get; init; } = [];

    public bool HasGuardrails => MaxLoss.HasValue || MaxTrades.HasValue || StopTime.HasValue;

    public static string ExperimentStatusLabel(string? status) => status switch
    {
        "followed" => "Followed",
        "partly" => "Partly followed",
        "not_followed" => "Not followed",
        "unknown" => "Unknown",
        _ => "No open experiment",
    };

    public string ToMarkdown(DateOnly target)
    {
        var p = CultureInfo.InvariantCulture;
        var md = new StringBuilder();
        md.Append("## Next-day brief: ").Append(target.ToString("yyyy-MM-dd (dddd)", p)).Append("\n\n");
        md.Append("**").Append(Headline).Append("**\n\n");
        if (ExperimentStatus != "none")
            md.Append("Last experiment: ").Append(ExperimentStatusLabel(ExperimentStatus)).Append(string.IsNullOrWhiteSpace(ExperimentNote) ? string.Empty : $". {ExperimentNote.Trim()}").Append("\n\n");
        Items("Watch out", WatchOuts);
        Items("Worked recently", WorkedRecently);
        if (Rules.Count > 0)
        {
            md.Append("### If-then rules\n\n");
            foreach (var rule in Rules) md.Append("- If ").Append(rule.If.Trim()).Append(" → then ").Append(rule.Then.Trim()).Append('\n');
            md.Append('\n');
        }
        if (HasGuardrails)
        {
            md.Append("### Guardrails\n\n");
            if (MaxLoss is { } maxLoss) md.Append("- Max loss: ").Append(maxLoss.ToString("0.##", p)).Append('\n');
            if (MaxTrades is { } maxTrades) md.Append("- Max trades: ").Append(maxTrades).Append('\n');
            if (StopTime is { } stop) md.Append("- No new entries from ").Append(stop.ToString("HH:mm", p)).Append('\n');
            if (!string.IsNullOrWhiteSpace(GuardrailReason)) md.Append("- Why: ").Append(GuardrailReason.Trim()).Append('\n');
            md.Append('\n');
        }
        if (Conditions.Count > 0)
        {
            md.Append("### Conditions\n\n");
            foreach (var condition in Conditions)
                md.Append("- ").Append(condition.Condition.Trim()).Append(": ").Append(condition.History.Trim()).Append(" (").Append(CohortReliability.Label(condition.Reliability)).Append(")\n");
            md.Append('\n');
        }
        if (Setups.Count > 0)
        {
            md.Append("### Setups\n\n");
            foreach (var setup in Setups) md.Append("- ").Append(setup.Setup.Trim()).Append(" (").Append(setup.Stance).Append("): ").Append(setup.Reason.Trim()).Append('\n');
            md.Append('\n');
        }
        if (Experiment is { } experiment)
        {
            md.Append("### Experiment").Append(experiment.CarriedOver ? " (carried over)" : string.Empty).Append("\n\n").Append(experiment.Experiment.Trim()).Append("\n\n");
            if (!string.IsNullOrWhiteSpace(experiment.Rationale)) md.Append("Why: ").Append(experiment.Rationale.Trim()).Append('\n');
            if (!string.IsNullOrWhiteSpace(experiment.SuccessMeasure)) md.Append("Measure: ").Append(experiment.SuccessMeasure.Trim()).Append('\n');
        }
        return md.ToString().TrimEnd() + "\n";

        void Items(string title, IReadOnlyList<BriefItemView> items)
        {
            if (items.Count == 0) return;
            md.Append("### ").Append(title).Append("\n\n");
            foreach (var item in items)
            {
                md.Append("- ").Append(item.Text.Trim());
                if (!string.IsNullOrWhiteSpace(item.Trigger)) md.Append(" Trigger: ").Append(item.Trigger.Trim());
                if (item.Citations.Count > 0) md.Append(" (").Append(string.Join(", ", item.Citations.Select(c => c.Id))).Append(')');
                md.Append('\n');
            }
            md.Append('\n');
        }
    }
}
