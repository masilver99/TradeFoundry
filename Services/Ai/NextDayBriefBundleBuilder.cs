using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradeFoundry.Core;
using TradeFoundry.Data;

namespace TradeFoundry.Services.Ai;

public sealed record NextDayBriefManifestTrade(string ReviewKey, DateOnly Date, string Label);

public sealed record NextDayBriefManifestSignal(string Key, string Text, string Recent, string Baseline);

public sealed record NextDayBriefManifestCohort(string Key, string Label, string Detail, int SampleSize, string Unit, string Reliability);

/// <summary>What a brief was built from, stored with the run so the page can link citations and show the numbers behind them.</summary>
public sealed record NextDayBriefManifest
{
    public DateOnly TargetDate { get; init; }
    public int LookbackSessions { get; init; }
    public int BaselineCalendarDays { get; init; }
    public IReadOnlyList<DateOnly> Sessions { get; init; } = [];
    public int TradeCount { get; init; }
    public int BaselineSessions { get; init; }
    public IReadOnlyList<NextDayBriefManifestTrade> Trades { get; init; } = [];
    public IReadOnlyList<NextDayBriefManifestSignal> Signals { get; init; } = [];
    public IReadOnlyList<NextDayBriefManifestCohort> Cohorts { get; init; } = [];
    public DailyLimitSettings RulesSnapshot { get; init; } = new();
    public string ExperimentSource { get; init; } = "none";
    public string ExperimentText { get; init; } = string.Empty;
    public int DayReviewsIncluded { get; init; }
    public string MarketSymbol { get; init; } = string.Empty;
    public int FeedbackItems { get; init; }
    public int EvidenceCharacters { get; init; }
    public int EstimatedInputTokens { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public bool HasContent => Sessions.Count > 0;
    public DateOnly? LastSession => Sessions.Count > 0 ? Sessions[^1] : null;

    public BriefCitation Cite(string id)
    {
        if (Trades.FirstOrDefault(t => t.ReviewKey == id) is { } trade) return new BriefCitation(id, "trade", trade.Label, null, trade.Date, null);
        if (DateOnly.TryParseExact(id, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && Sessions.Contains(date))
            return new BriefCitation(id, "session", date.ToString("ddd MMM d", CultureInfo.InvariantCulture), null, date, null);
        if (Signals.FirstOrDefault(s => s.Key == id) is { } signal)
            return new BriefCitation(id, "signal", signal.Text, $"Recent: {signal.Recent} · baseline: {signal.Baseline}", null, null);
        if (Cohorts.FirstOrDefault(c => c.Key == id) is { } cohort)
            return new BriefCitation(id, "cohort", cohort.Label, $"{cohort.Detail} · {CohortReliability.Label(cohort.Reliability)}", null, cohort);
        return new BriefCitation(id, "unknown", id, null, null, null);
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static NextDayBriefManifest? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<NextDayBriefManifest>(json, JsonOptions); }
        catch (JsonException) { return null; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}

public sealed record NextDayBriefBundle(string EvidenceText, NextDayBriefManifest Manifest, string TimeZoneId);

/// <summary>
/// Turns a journal's history before a session into the evidence a brief is written from. Every number is computed here
/// (via <see cref="NextDayBriefStatistics"/>); the model only chooses and words them. Text only, no images.
/// </summary>
public sealed class NextDayBriefBundleBuilder(TradeFoundryDb database, TradeReviewService reviews, TradingSetupService setups, MarketProbabilityService? market)
{
    public const int SoftEvidenceLimit = 60_000;
    public const int MaxJournalCharacters = 1_500;
    public const int MaxQuotedCharacters = 400;
    public const int RecentSetupSessions = 20;
    public const int MaxNotUsefulFeedback = 10;

    public NextDayBriefBundle Describe(Guid journalId, DateOnly target, int? lookbackSessions = null)
    {
        var journal = database.GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var lookback = NextDayBriefStatistics.ClampLookback(lookbackSessions);
        var zone = DayReviewBundleBuilder.ResolveZone(journal.TimeZone);
        var currency = string.IsNullOrWhiteSpace(journal.Currency) ? "USD" : journal.Currency;
        var limits = database.GetDailyLimitSettings(journalId);
        var annotations = database.GetTradeReviewAnnotations(journalId);
        var eligible = NextDayBriefStatistics.EligibleTrades(database.GetAllTrades(journalId), target, journal.TimeZone);
        var (marketDays, marketSymbol) = MarketDayLookup.ForTrades(market, journalId, target, eligible, _ => true);

        var stats = NextDayBriefStatistics.Build(new NextDayBriefInput
        {
            TargetDate = target,
            TimeZoneId = journal.TimeZone,
            Trades = eligible,
            Limits = limits,
            Annotations = annotations,
            MarketDays = marketDays,
            LookbackSessions = lookback,
        });

        var warnings = new List<string>();
        var recentDates = stats.RecentSessions.Select(day => day.Date).ToArray();
        var dayReviews = recentDates.Length == 0
            ? new Dictionary<DateOnly, AiReviewRun>()
            : database.GetLatestCompletedAiReviewRuns(journalId, AiRunScopes.Day, recentDates[0], recentDates[^1]);
        var experiment = OpenExperiment(journalId, recentDates, journal.TimeZone);
        var feedback = recentDates.Length == 0 ? [] : database.GetRecentAiBriefFeedback(journalId, target);

        var text = new StringBuilder();
        text.Append("# Next-day brief for ").Append(target.ToString("yyyy-MM-dd (dddd)", CultureInfo.InvariantCulture)).Append('\n');
        text.Append("Journal: ").Append(DayReviewBundleBuilder.OneLine(journal.Name)).Append(" · context: ").Append(journal.ExecutionContext)
            .Append(" · currency: ").Append(currency).Append(" · times are ").Append(zone.Id).Append(" local time")
            .Append(" · evidence covers sessions before ").Append(target.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(" only\n\n");

        AppendRules(text, limits, currency);
        AppendExperiment(text, experiment, currency);
        AppendWindows(text, stats, currency);
        AppendSignals(text, stats);
        AppendConditions(text, stats, target, currency);
        AppendMarket(text, journalId, target, marketDays, marketSymbol);
        AppendSetups(text, journalId, target, stats, journal.TimeZone, currency);
        AppendTags(text, journal, target);
        AppendFeedback(text, feedback);

        var sessionBlocks = stats.RecentSessions.Reverse()
            .Select(day => SessionBlock(journalId, day, dayReviews.GetValueOrDefault(day.Date), zone, currency, journal.TimeZone))
            .ToList();
        var fixedLength = text.Length;
        var collapsed = 0;
        // Oldest sessions lose their detail first when the evidence would be too long.
        for (var index = sessionBlocks.Count - 1; index >= 0 && fixedLength + sessionBlocks.Sum(block => block.Text.Length) > SoftEvidenceLimit; index--)
        {
            sessionBlocks[index] = sessionBlocks[index] with { Text = sessionBlocks[index].Summary };
            collapsed++;
        }
        if (collapsed > 0) warnings.Add($"The {collapsed} oldest session(s) were shortened to a one-line summary to keep the brief within size.");
        text.Append("## Last ").Append(stats.RecentSessions.Count).Append(" sessions, newest first\n");
        if (sessionBlocks.Count == 0) text.Append("No completed sessions before this date.\n");
        foreach (var block in sessionBlocks) text.Append(block.Text);
        text.Append('\n');

        var gaps = DataGaps(stats, marketDays.Count > 0);
        text.Append("## Data gaps\n");
        if (gaps.Count == 0) text.Append("None noted.\n");
        foreach (var gap in gaps) text.Append("- ").Append(gap).Append('\n');

        var evidence = DayReviewBundleBuilder.WrapEvidence(text.ToString());
        var manifest = new NextDayBriefManifest
        {
            TargetDate = target,
            LookbackSessions = lookback,
            BaselineCalendarDays = NextDayBriefStatistics.DefaultBaselineCalendarDays,
            Sessions = recentDates,
            TradeCount = stats.Recent.Trades,
            BaselineSessions = stats.Baseline.Sessions,
            Trades = stats.RecentSessions.SelectMany(day => day.CompletedTrades.Select(trade => new NextDayBriefManifestTrade(trade.ReviewKey, day.Date,
                $"{(string.IsNullOrWhiteSpace(trade.Instrument) ? trade.Symbol : trade.Instrument)} {trade.Direction} {TimeZoneInfo.ConvertTime(trade.EntryUtc, zone):HH:mm} · {day.Date:MMM d}"))).ToList(),
            Signals = stats.Signals.Select(signal => new NextDayBriefManifestSignal(signal.Key, signal.Text, signal.Recent, signal.Baseline)).ToList(),
            Cohorts = stats.Cohorts.Select(cohort => new NextDayBriefManifestCohort(cohort.Key, cohort.Label, CohortDetail(cohort, currency), cohort.SampleSize, cohort.Unit, cohort.Reliability)).ToList(),
            RulesSnapshot = limits,
            ExperimentSource = experiment.Source,
            ExperimentText = experiment.Text,
            DayReviewsIncluded = dayReviews.Count,
            MarketSymbol = marketSymbol,
            FeedbackItems = feedback.Count,
            EvidenceCharacters = evidence.Length,
            EstimatedInputTokens = DayReviewBundleBuilder.EstimateTextTokens(evidence),
            Warnings = warnings,
        };
        return new NextDayBriefBundle(evidence, manifest, journal.TimeZone);
    }

    /// <summary>The request and a hash identifying the exact evidence and instructions sent.</summary>
    public static (AiRequest Request, string BundleHash) BuildRequest(NextDayBriefBundle bundle, string model, string? reasoningEffort, string instructions)
    {
        var request = new AiRequest
        {
            Model = model,
            ReasoningEffort = reasoningEffort,
            Instructions = instructions,
            OutputSchema = new AiJsonSchema(NextDayBriefPrompts.SchemaName, NextDayBriefPrompts.Schema()),
            Messages = [AiMessage.Text(AiRole.User, bundle.EvidenceText)],
        };
        return (request, EvidenceHash(bundle.EvidenceText, instructions));
    }

    public static string EvidenceHash(string evidence, string instructions) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evidence + "\n\u0000\n" + instructions))).ToLowerInvariant();

    internal sealed record OpenExperimentInfo(string Source, string Text, DateOnly? Date, SessionPlan? Plan, IReadOnlyList<DayFlag> Checks);

    private sealed record SessionBlockText(string Text, string Summary);

    /// <summary>The experiment the last session ran, from its plan first, then its brief, then its day review.</summary>
    private OpenExperimentInfo OpenExperiment(Guid journalId, IReadOnlyList<DateOnly> sessions, string timeZoneId)
    {
        if (sessions.Count == 0) return new("none", string.Empty, null, null, []);
        var last = sessions[^1];
        var plan = database.GetSessionPlan(journalId, last);
        if (plan.Exists && plan.HasContent)
        {
            var dayTrades = reviews.GetDay(journalId, last).CompletedTrades.Select(t => t.Trade).ToArray();
            var checks = SessionPlanCheck.Check(plan, dayTrades, timeZoneId, database.GetSessionPlanHistory(journalId, last));
            return new("plan", plan.Experiment, last, plan, checks);
        }
        if (database.GetLatestCompletedAiReviewRuns(journalId, AiRunScopes.NextDay, last, last).GetValueOrDefault(last) is { } brief
            && NextDayBriefOutput.TryParse(brief.OutputText)?.Experiment is { Experiment.Length: > 0 } briefExperiment)
            return new("brief", $"{briefExperiment.Experiment} (measure: {briefExperiment.SuccessMeasure})", last, null, []);
        if (database.GetLatestCompletedAiReviewRuns(journalId, AiRunScopes.Day, last, last).GetValueOrDefault(last) is { } review
            && DayReviewOutput.TryParse(review.OutputText)?.NextSessionExperiment is { Experiment.Length: > 0 } reviewExperiment)
            return new("day review", $"{reviewExperiment.Experiment} (measure: {reviewExperiment.SuccessMeasure})", last, null, []);
        return new("none", string.Empty, null, null, []);
    }

    private static void AppendRules(StringBuilder text, DailyLimitSettings limits, string currency)
    {
        text.Append("## Trader's rules (journal settings)\n");
        text.Append("- Max daily loss: ").Append(limits.MaxDailyLoss is { } loss ? DayReviewBundleBuilder.Money(loss, currency) : "not set").Append('\n');
        text.Append("- Daily profit goal: ").Append(limits.DailyProfitGoal is { } goal ? DayReviewBundleBuilder.Money(goal, currency) : "not set").Append('\n');
        text.Append("- Revenge window: an entry within ").Append(limits.RevengeWindowMinutes).Append(" min of a losing exit counts as a quick re-entry\n\n");
    }

    private static void AppendExperiment(StringBuilder text, OpenExperimentInfo experiment, string currency)
    {
        text.Append("## Open experiment\n");
        if (experiment.Source == "none")
        {
            text.Append("None.\n\n");
            return;
        }
        text.Append("- Source: ").Append(experiment.Source).Append(" for ").Append(experiment.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n');
        if (experiment.Plan is { } plan)
        {
            text.Append('\n');
            DayReviewBundleBuilder.AppendPlan(text, new DayReviewPlanEvidence(plan, experiment.Checks), currency, "### Last session's plan vs what happened");
        }
        else
        {
            text.Append("- Experiment: ").Append(DayReviewBundleBuilder.OneLine(experiment.Text)).Append('\n');
            text.Append("- Trader's result: not recorded\n\n");
        }
    }

    private static void AppendWindows(StringBuilder text, NextDayBriefStats stats, string currency)
    {
        text.Append("## Behavior: recent sessions vs baseline vs all time (TradeFoundry calculations)\n");
        text.Append("| measure | recent | baseline | all time |\n|---|---|---|---|\n");
        var windows = new[] { stats.Recent, stats.Baseline, stats.AllTime };
        Row("sessions (dates)", w => w.Sessions == 0 ? "none" : $"{w.Sessions} ({w.From:yyyy-MM-dd}…{w.To:yyyy-MM-dd})");
        Row("trades", w => w.Trades.ToString(CultureInfo.InvariantCulture));
        Row("green sessions", w => w.Sessions == 0 ? "n/a" : $"{w.GreenSessions} of {w.Sessions}");
        Row("net P&L", w => DayReviewBundleBuilder.Money(w.NetPnl, currency));
        Row("median trades per session", w => Num(w.MedianTradesPerSession));
        Row("win rate", w => Pct(w.WinRate));
        Row("break-even win rate for this payoff", w => Pct(w.BreakEvenWinRate));
        Row("average win / average loss", w => $"{Money(w.AverageWin, currency)} / {Money(w.AverageLoss, currency)}");
        Row("median winner / median loser (points)", w => $"{Num(w.MedianWinnerPoints)} / {Num(w.MedianLoserPoints)}");
        Row("expectancy per trade", w => Money(w.ExpectancyPerTrade, currency));
        Row("largest loss", w => Money(w.LargestLoss, currency));
        Row("average contracts", w => Num(w.AverageContracts));
        Row("median first entry / last exit", w => $"{Clock(w.MedianFirstEntry)} / {Clock(w.MedianLastExit)}");
        Row("sessions with a quick re-entry after a loss", w => w.Sessions == 0 ? "n/a" : $"{w.RevengeSessions} of {w.Sessions}");
        Row("sessions that hit the max daily loss", w => w.Sessions == 0 ? "n/a" : $"{w.MaxLossSessions} of {w.Sessions}");
        Row("median give-back from the day's peak", w => Money(w.MedianGiveBack, currency));
        Row("trades with risk (R) recorded", w => $"{w.RCoverage} of {w.Trades}");
        Row("trades the trader reviewed", w => $"{w.ReviewedTrades} of {w.Trades}");
        text.Append("Current streak: ").Append(stats.StreakAtTarget switch
        {
            > 0 => $"{stats.StreakAtTarget} green session(s)",
            < 0 => $"{-stats.StreakAtTarget} red session(s)",
            _ => "none",
        }).Append("\n\n");

        void Row(string label, Func<BehaviorWindow, string> value) =>
            text.Append("| ").Append(label).Append(" | ").Append(string.Join(" | ", windows.Select(value))).Append(" |\n");
    }

    private static void AppendSignals(StringBuilder text, NextDayBriefStats stats)
    {
        text.Append("## Signals (deterministic; cite by id)\n");
        if (stats.Signals.Count == 0) text.Append("No behavior signals fired.\n");
        foreach (var signal in stats.Signals)
            text.Append("- ").Append(signal.Key).Append(" · ").Append(signal.Text).Append(" · recent: ").Append(signal.Recent).Append(" · baseline: ").Append(signal.Baseline).Append('\n');
        text.Append('\n');
    }

    private static void AppendConditions(StringBuilder text, NextDayBriefStats stats, DateOnly target, string currency)
    {
        text.Append("## Conditions for ").Append(target.ToString("dddd", CultureInfo.InvariantCulture)).Append(" (the trader's own history; cite by id)\n");
        if (!stats.HasMarketDays) text.Append("No classified market days are available, so there are no market-type or gap cohorts.\n");
        else text.Append("Tomorrow's market type and gap are not known yet; every branch is listed.\n");
        foreach (var cohort in stats.Cohorts)
            text.Append("- ").Append(cohort.Key).Append(" · ").Append(cohort.Label).Append(" · ").Append(CohortDetail(cohort, currency))
                .Append(" · reliability: ").Append(cohort.Reliability).Append('\n');
        text.Append('\n');
    }

    internal static string CohortDetail(BriefCohort cohort, string currency)
    {
        if (cohort.Unit == "trade")
            return $"{cohort.Trades} trades on {cohort.Sessions} sessions · win rate {Pct(cohort.WinRate)} · net {Money(cohort.NetPnl, currency)}";
        if (cohort.Sessions == 0) return "0 sessions";
        var interval = cohort.GreenLower is { } lower && cohort.GreenUpper is { } upper ? $" [{Pct(lower)}–{Pct(upper)}]" : string.Empty;
        return $"{cohort.Sessions} sessions · green {Pct(cohort.GreenRate)}{interval} · avg net {Money(cohort.AverageNetPerSession, currency)} · avg {Num(cohort.AverageTradesPerSession)} trades";
    }

    private void AppendMarket(StringBuilder text, Guid journalId, DateOnly target, IReadOnlyList<MarketDayFeature> marketDays, string marketSymbol)
    {
        text.Append("## Market base rates (historical frequencies, not a forecast)\n");
        if (market is null || marketDays.Count == 0)
        {
            text.Append("No market data.\n\n");
            return;
        }
        var symbol = marketSymbol == "ES/MES" ? null : marketSymbol;
        Query($"{target.DayOfWeek}s", new MarketProbabilityQuery { Symbol = symbol, AsOfDate = target, DayOfWeek = target.DayOfWeek });
        var last = marketDays.MaxBy(day => day.TradeDate)!;
        text.Append("- Last classified session ").Append(last.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(": ")
            .Append(NextDayBriefStatistics.MarketTypeLabel(last.MarketType)).Append(", direction ").Append(last.Direction.ToString().ToLowerInvariant())
            .Append(", volatility ").Append(last.VolatilityRegime.ToString().ToLowerInvariant()).Append('\n');
        if (last.VolatilityRegime != VolatilityRegime.Unknown)
            Query($"{target.DayOfWeek}s if volatility stays {last.VolatilityRegime.ToString().ToLowerInvariant()}",
                new MarketProbabilityQuery { Symbol = symbol, AsOfDate = target, DayOfWeek = target.DayOfWeek, VolatilityRegime = last.VolatilityRegime });
        text.Append('\n');

        void Query(string label, MarketProbabilityQuery query)
        {
            try
            {
                var result = market.GetProbabilities(journalId, query);
                if (result.SampleSize == 0) return;
                text.Append("- ").Append(marketSymbol).Append(' ').Append(label).Append(" (n=").Append(result.SampleSize).Append("): ")
                    .Append(string.Join(", ", result.MarketTypes.Select(estimate =>
                        $"{estimate.Outcome} {Pct(estimate.AdjustedProbability ?? estimate.RawProbability)}"))).Append('\n');
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
            {
            }
        }
    }

    private void AppendSetups(StringBuilder text, Guid journalId, DateOnly target, NextDayBriefStats stats, string timeZoneId, string currency)
    {
        var zone = TimeZoneCatalog.Resolve(timeZoneId);
        var sessions = DailyTradeAggregation.Build(stats.Trades, timeZoneId).Select(day => day.Date).TakeLast(RecentSetupSessions).ToArray();
        var recentStart = sessions.Length > 0 ? sessions[0] : target;
        var eligible = stats.Trades.Select(trade => trade.Id).ToHashSet();
        IReadOnlyList<SetupPerformanceSummary> recent, allTime;
        try
        {
            allTime = setups.GetPerformance(journalId, trade => eligible.Contains(trade.Id));
            recent = setups.GetPerformance(journalId, trade => eligible.Contains(trade.Id) && JournalFilter.TradeDate(trade, zone) >= recentStart);
        }
        catch (InvalidOperationException)
        {
            return;
        }
        text.Append("## Setups: last ").Append(RecentSetupSessions).Append(" sessions vs all time\n");
        var rows = recent.Where(row => row.Trades > 0).ToArray();
        if (rows.Length == 0) text.Append("No setups attached to trades in the last ").Append(RecentSetupSessions).Append(" sessions.\n");
        foreach (var row in rows)
        {
            var all = allTime.FirstOrDefault(item => item.SetupId == row.SetupId && item.SetupVersionId == row.SetupVersionId);
            text.Append("- ").Append(DayReviewBundleBuilder.OneLine(row.SetupName)).Append(" v").Append(row.Version)
                .Append(" · recent ").Append(SetupLine(row, currency))
                .Append(" · all time ").Append(all is null ? "n/a" : SetupLine(all, currency)).Append('\n');
        }
        text.Append('\n');
    }

    private static string SetupLine(SetupPerformanceSummary row, string currency) =>
        $"{row.Trades} trades, win rate {(row.WinRatePercent is { } win ? $"{win:0}%" : "n/a")}, avg {Money(row.AveragePnl, currency)}" +
        (row.AverageR is { } r ? $", avg {r.ToString("0.##", CultureInfo.InvariantCulture)}R" : string.Empty) +
        $" ({NextDayBriefStatistics.ReliabilityFor("trade", row.Trades)})";

    private void AppendTags(StringBuilder text, Journal journal, DateOnly target)
    {
        TagPerformanceReport report;
        try
        {
            report = TagPerformanceReport.Load(database, journal, new JournalFilterScope(JournalFilter.None, journal.TimeZone, null, target.AddDays(-1)), TagTarget.Trade, null);
        }
        catch (InvalidOperationException)
        {
            return;
        }
        var rows = report.Rows.Where(row => row.Standing == TagStanding.Ranked && row.Tag.Known == TagKnown.Beforehand)
            .OrderBy(row => row.Rank ?? int.MaxValue).Take(5).ToArray();
        text.Append("## Tags known before entry (ranked by the Tag Report)\n");
        if (rows.Length == 0) text.Append("No ranked tags known beforehand.\n");
        foreach (var row in rows)
        {
            var estimate = report.UsesR ? row.Sample.R : row.Sample.Pnl;
            text.Append("- ").Append(DayReviewBundleBuilder.OneLine(row.Tag.Name)).Append(" · ").Append(row.Sample.Count).Append(" trades · win rate ")
                .Append(Pct(row.Sample.WinRate)).Append(" · expectancy ").Append(Num(estimate.Mean)).Append(report.UsesR ? "R" : string.Empty)
                .Append(" (range ").Append(Num(estimate.Lower)).Append("…").Append(Num(estimate.Upper)).Append(")\n");
        }
        text.Append('\n');
    }

    private static void AppendFeedback(StringBuilder text, IReadOnlyList<AiBriefFeedbackRow> feedback)
    {
        if (feedback.Count == 0) return;
        text.Append("## Trader's feedback on recent briefs\n");
        var outcomes = feedback.Where(row => row.Feedback.Item.StartsWith("watch_outs/", StringComparison.Ordinal) && row.Feedback.Outcome is not null).ToArray();
        if (outcomes.Length > 0)
            text.Append("- Watch-outs the trader marked: ").Append(outcomes.Count(row => row.Feedback.Outcome == BriefItemOutcomes.Happened)).Append(" happened, ")
                .Append(outcomes.Count(row => row.Feedback.Outcome == BriefItemOutcomes.DidNot)).Append(" did not, ")
                .Append(outcomes.Count(row => row.Feedback.Outcome == BriefItemOutcomes.NotApplicable)).Append(" not applicable\n");
        var notUseful = feedback.Where(row => row.Feedback.Useful == false).Take(MaxNotUsefulFeedback).ToArray();
        foreach (var row in notUseful)
        {
            if (ItemText(row) is { Length: > 0 } itemText)
                text.Append("- Marked not useful (brief for ").Append(row.SessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("): \"")
                    .Append(Quote(itemText)).Append("\"\n");
        }
        var useful = feedback.Count(row => row.Feedback.Useful == true);
        if (useful > 0) text.Append("- Items marked useful: ").Append(useful).Append('\n');
        text.Append('\n');
    }

    /// <summary>The text of a brief item named like <c>watch_outs/1</c>, from the stored output.</summary>
    internal static string? ItemText(AiBriefFeedbackRow row)
    {
        if (NextDayBriefOutput.TryParse(row.OutputText) is not { } output) return null;
        var parts = row.Feedback.Item.Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index)) return null;
        return parts[0] switch
        {
            "worked_recently" => output.WorkedRecently?.ElementAtOrDefault(index)?.Observation,
            "watch_outs" => output.WatchOuts?.ElementAtOrDefault(index)?.Observation,
            "conditions" => output.Conditions?.ElementAtOrDefault(index) is { } c ? $"{c.Condition}: {c.History}" : null,
            "setups" => output.Setups?.ElementAtOrDefault(index) is { } s ? $"{s.Setup} ({s.Stance}): {s.Reason}" : null,
            "if_then_rules" => output.IfThenRules?.ElementAtOrDefault(index) is { } r ? $"If {r.If} then {r.Then}" : null,
            "experiment" => output.Experiment?.Experiment,
            "guardrails" => output.Guardrails?.Reason,
            "headline" => output.Headline,
            _ => null,
        };
    }

    private SessionBlockText SessionBlock(Guid journalId, DailyTradeSummary summary, AiReviewRun? dayReview, TimeZoneInfo zone, string currency, string timeZoneId)
    {
        var day = reviews.GetDay(journalId, summary.Date);
        var completed = summary.CompletedTrades;
        var wins = completed.Count(trade => trade.NetPnl > 0m);
        var header = new StringBuilder("\n### ").Append(summary.Date.ToString("yyyy-MM-dd (dddd)", CultureInfo.InvariantCulture))
            .Append(" · net ").Append(DayReviewBundleBuilder.Money(summary.RealizedNetPnl, currency))
            .Append(" · ").Append(completed.Count).Append(" trades (").Append(wins).Append(" W / ").Append(completed.Count(trade => trade.NetPnl < 0m)).Append(" L)");
        if (day.DailyRating.Rating is { } rating) header.Append(" · rated ").Append(rating).Append("/5");
        if (day.DailyTags.Tags.Count > 0) header.Append(" · day tags: ").Append(string.Join(", ", day.DailyTags.Tags.Select(tag => DayReviewBundleBuilder.OneLine(tag.Name))));
        var limits = database.GetDailyLimitSettings(journalId);
        var facts = TradeSequence.Build(completed, limits);
        var revenge = facts.Count(fact => fact.QuickReentryAfterLoss);
        if (revenge > 0) header.Append(" · ").Append(revenge).Append(" quick re-entr").Append(revenge == 1 ? "y" : "ies").Append(" after a loss");
        if (limits.MaxDailyLoss is { } maxLoss && TradeSequence.FirstCrossing(TradeSequence.ExitOrder(completed), running => running <= -maxLoss).HasValue)
            header.Append(" · hit the max daily loss");
        header.Append('\n');
        var summaryLine = header.ToString();

        var text = new StringBuilder(summaryLine);
        var journalText = LexicalPlainText.Extract(day.DailyJournal.Text).Trim();
        if (journalText.Length > 0) text.Append("- Daily journal: \"").Append(Quote(journalText, MaxJournalCharacters)).Append("\"\n");
        if (!string.IsNullOrWhiteSpace(day.DailyRating.Description)) text.Append("- Day rating note: \"").Append(Quote(day.DailyRating.Description)).Append("\"\n");
        var byKey = day.CompletedTrades.ToDictionary(item => item.Trade.ReviewKey, StringComparer.Ordinal);
        foreach (var trade in completed)
        {
            var p = CultureInfo.InvariantCulture;
            text.Append("- ").Append(trade.ReviewKey).Append(" · ").Append(TimeZoneInfo.ConvertTime(trade.EntryUtc, zone).ToString("HH:mm", p)).Append(' ')
                .Append(DayReviewBundleBuilder.OneLine(string.IsNullOrWhiteSpace(trade.Instrument) ? trade.Symbol : trade.Instrument)).Append(' ')
                .Append(trade.Direction).Append(' ').Append(trade.Quantity).Append(" · net ").Append(DayReviewBundleBuilder.Money(trade.NetPnl, currency))
                .Append(" · ").Append(trade.GrossPoints.ToString("0.##", p)).Append(" pts");
            if (trade.RMultiple is { } r) text.Append(" · ").Append(r.ToString("0.##", p)).Append('R');
            if (trade.MaePoints is { } mae) text.Append(" · MAE ").Append(mae.ToString("0.##", p));
            if (trade.MfePoints is { } mfe) text.Append(" · MFE ").Append(mfe.ToString("0.##", p));
            if (!string.IsNullOrWhiteSpace(trade.ExitType)) text.Append(" · exit ").Append(trade.ExitType);
            if (byKey.TryGetValue(trade.ReviewKey, out var item))
            {
                var review = item.Annotation;
                var setupName = item.SetupWorkspace.Evaluations.FirstOrDefault(e => e.Association.Role == TradeSetupRole.Primary)?.Setup.Name ?? review.Setup;
                if (!string.IsNullOrWhiteSpace(setupName)) text.Append(" · setup ").Append(DayReviewBundleBuilder.OneLine(setupName));
                if (review.Tags.Count > 0) text.Append(" · tags ").Append(string.Join(", ", review.Tags.Select(DayReviewBundleBuilder.OneLine)));
                if (!string.IsNullOrWhiteSpace(review.EmotionalState)) text.Append(" · felt ").Append(TradeReviewChoices.EmotionalStateLabel(review.EmotionalState));
                var grades = new[] { ("entry", review.EntryGrade), ("mgmt", review.ManagementGrade), ("exit", review.ExitGrade) }
                    .Where(g => !string.IsNullOrWhiteSpace(g.Item2)).Select(g => $"{g.Item1} {g.Item2}").ToArray();
                if (grades.Length > 0) text.Append(" · grades ").Append(string.Join(", ", grades));
                text.Append('\n');
                if (!string.IsNullOrWhiteSpace(review.Mistakes)) text.Append("  - mistakes: \"").Append(Quote(review.Mistakes)).Append("\"\n");
                if (!string.IsNullOrWhiteSpace(review.Lessons)) text.Append("  - lessons: \"").Append(Quote(review.Lessons)).Append("\"\n");
                var note = LexicalPlainText.Extract(review.ReviewNote).Trim();
                if (note.Length > 0) text.Append("  - note: \"").Append(Quote(note)).Append("\"\n");
            }
            else
            {
                text.Append('\n');
            }
        }
        var plan = database.GetSessionPlan(journalId, summary.Date);
        if (plan.Exists && plan.HasContent)
        {
            var checks = SessionPlanCheck.Check(plan, completed, timeZoneId, database.GetSessionPlanHistory(journalId, summary.Date));
            text.Append("- Plan checks: ").Append(checks.Count == 0 ? "none" : string.Join("; ", checks.Select(check => check.Title))).Append('\n');
        }
        if (dayReview is not null && DayReviewOutput.TryParse(dayReview.OutputText) is { } output)
        {
            text.Append("- AI day review (grade ").Append(DayReviewOutput.GradeLabel(output.ProcessGrade)).Append("): \"").Append(Quote(output.Summary)).Append("\"\n");
            foreach (var issue in output.ProcessIssues.Take(3)) text.Append("  - issue: ").Append(Quote(issue.Observation)).Append('\n');
            if (output.NextSessionExperiment is { Experiment.Length: > 0 } experiment) text.Append("  - its experiment: ").Append(Quote(experiment.Experiment)).Append('\n');
        }
        return new SessionBlockText(text.ToString(), summaryLine);
    }

    private static IReadOnlyList<string> DataGaps(NextDayBriefStats stats, bool hasMarket)
    {
        var gaps = new List<string>();
        if (stats.AllTime.Trades > 0 && stats.AllTime.RCoverage < stats.AllTime.Trades)
            gaps.Add($"Risk (R) is recorded on {stats.AllTime.RCoverage} of {stats.AllTime.Trades} trades.");
        if (stats.Recent.Trades > 0 && stats.Recent.ReviewedTrades == 0) gaps.Add("None of the recent trades have a written review.");
        if (stats.Baseline.Sessions < NextDayBriefStatistics.WeakSessions) gaps.Add($"The baseline has only {stats.Baseline.Sessions} sessions.");
        if (!hasMarket) gaps.Add("No classified market days (import intraday bars to get market-type and gap context).");
        return gaps;
    }

    private static string Quote(string value, int max = MaxQuotedCharacters)
    {
        var line = DayReviewBundleBuilder.OneLine(value).Replace('"', '\'');
        return line.Length <= max ? line : line[..max] + "…";
    }

    private static string Money(decimal? value, string currency) => value is { } v ? DayReviewBundleBuilder.Money(v, currency) : "n/a";
    private static string Num(decimal? value) => value is { } v ? v.ToString("0.##", CultureInfo.InvariantCulture) : "n/a";
    private static string Pct(decimal? value) => value is { } v ? NextDayBriefStatistics.Percent(v) : "n/a";
    private static string Clock(TimeOnly? value) => value is { } v ? NextDayBriefStatistics.Clock(v) : "n/a";
}
