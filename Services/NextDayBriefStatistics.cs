using System.Globalization;
using TradeFoundry.Core;

namespace TradeFoundry.Services;

/// <summary>Everything the next-day brief's numbers are computed from. Nothing here reads the database.</summary>
public sealed class NextDayBriefInput
{
    /// <summary>The session the brief prepares for. Only trades and market days before it count.</summary>
    public DateOnly TargetDate { get; init; }
    public string TimeZoneId { get; init; } = "UTC";
    /// <summary>The journal's trades; anything not completed before <see cref="TargetDate"/> is ignored here.</summary>
    public IReadOnlyList<Trade> Trades { get; init; } = Array.Empty<Trade>();
    public DailyLimitSettings Limits { get; init; } = new();
    public IReadOnlyDictionary<string, TradeReviewAnnotation> Annotations { get; init; } = new Dictionary<string, TradeReviewAnnotation>();
    /// <summary>Classified market days; days on or after <see cref="TargetDate"/> are ignored.</summary>
    public IReadOnlyList<MarketDayFeature> MarketDays { get; init; } = Array.Empty<MarketDayFeature>();
    public int LookbackSessions { get; init; } = NextDayBriefStatistics.DefaultLookbackSessions;
    public int BaselineCalendarDays { get; init; } = NextDayBriefStatistics.DefaultBaselineCalendarDays;
}

/// <summary>Behavior over a set of sessions. Money is in the journal's currency; nulls mean there was nothing to measure.</summary>
public sealed record BehaviorWindow
{
    public string Name { get; init; } = string.Empty;
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    public int Sessions { get; init; }
    public int Trades { get; init; }
    public int GreenSessions { get; init; }
    public decimal NetPnl { get; init; }
    public decimal? MedianTradesPerSession { get; init; }
    public decimal? WinRate { get; init; }
    public decimal? AverageWin { get; init; }
    public decimal? AverageLoss { get; init; }
    public decimal? ExpectancyPerTrade { get; init; }
    /// <summary>The win rate at which this window's average win and average loss break even: |loss| / (win + |loss|).</summary>
    public decimal? BreakEvenWinRate { get; init; }
    public decimal? MedianWinnerPoints { get; init; }
    public decimal? MedianLoserPoints { get; init; }
    public decimal? MedianWinner { get; init; }
    public decimal? MedianLoser { get; init; }
    public decimal? LargestLoss { get; init; }
    public decimal? AverageContracts { get; init; }
    public TimeOnly? MedianFirstEntry { get; init; }
    public TimeOnly? MedianLastExit { get; init; }
    public int RevengeSessions { get; init; }
    public int MaxLossSessions { get; init; }
    public decimal? MedianGiveBack { get; init; }
    public int RCoverage { get; init; }
    public int ReviewedTrades { get; init; }
}

/// <summary>A deterministic behavior change worth the model's attention. <see cref="Key"/> is the id the brief cites.</summary>
public sealed record BehaviorSignal(string Key, string Text, string Recent, string Baseline, string Severity);

public static class CohortReliability
{
    public const string Usable = "usable";
    public const string Weak = "weak";
    public const string TooSmall = "too_small";

    public static string Label(string? value) => value switch
    {
        Usable => "usable",
        Weak => "weak",
        TooSmall => "too small",
        _ => value ?? string.Empty,
    };

    public static int Rank(string? value) => value switch { Usable => 2, Weak => 1, _ => 0 };
}

/// <summary>The trader's history under one condition. <see cref="Key"/> is the id the brief cites.</summary>
public sealed record BriefCohort
{
    public string Key { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    /// <summary>"session" cohorts count sessions; "trade" cohorts count trades.</summary>
    public string Unit { get; init; } = "session";
    public int Sessions { get; init; }
    public int Trades { get; init; }
    public decimal? GreenRate { get; init; }
    public decimal? GreenLower { get; init; }
    public decimal? GreenUpper { get; init; }
    public decimal? AverageNetPerSession { get; init; }
    public decimal? AverageTradesPerSession { get; init; }
    public decimal? NetPnl { get; init; }
    public decimal? WinRate { get; init; }
    public string Reliability { get; init; } = CohortReliability.TooSmall;

    public int SampleSize => Unit == "trade" ? Trades : Sessions;
}

public sealed record NextDayBriefStats
{
    public DateOnly TargetDate { get; init; }
    public IReadOnlyList<DailyTradeSummary> RecentSessions { get; init; } = Array.Empty<DailyTradeSummary>();
    public BehaviorWindow Recent { get; init; } = new();
    public BehaviorWindow Baseline { get; init; } = new();
    public BehaviorWindow AllTime { get; init; } = new();
    public IReadOnlyList<BehaviorSignal> Signals { get; init; } = Array.Empty<BehaviorSignal>();
    public IReadOnlyList<BriefCohort> Cohorts { get; init; } = Array.Empty<BriefCohort>();
    /// <summary>Positive for a green streak, negative for a red one, counted in sessions up to the target.</summary>
    public int StreakAtTarget { get; init; }
    public bool HasMarketDays { get; init; }
    public IReadOnlyList<Trade> Trades { get; init; } = Array.Empty<Trade>();
}

/// <summary>
/// The numbers behind a next-day brief. Every figure the model sees is computed here, with its sample size, so the model
/// only chooses and words them. Pure and deterministic.
/// </summary>
public static class NextDayBriefStatistics
{
    public const int DefaultLookbackSessions = 5;
    public const int MinLookbackSessions = 3;
    public const int MaxLookbackSessions = 10;
    public const int DefaultBaselineCalendarDays = 90;
    public const int HourCohortCalendarDays = 90;

    public const int UsableSessions = 15;
    public const int WeakSessions = 8;
    public const int UsableTrades = 30;
    public const int WeakTrades = 15;

    public const decimal TradesPerSessionRatio = 1.5m;
    public const decimal TradesPerSessionMinimumIncrease = 2m;
    public const decimal SizeRatio = 1.25m;
    public const int RevengeSessionsThreshold = 2;
    public const int EarlierEntryMinutes = 15;
    public const int LaterExitMinutes = 30;
    public const int BelowBreakEvenMinimumTrades = 10;
    public const decimal OutsizedLoserRatio = 2m;
    public const decimal GiveBackRatio = 1.5m;
    public const int ReviewsLapsedSessions = 3;
    public const int RedStreakThreshold = 2;

    public static int ClampLookback(int? value) => Math.Clamp(value ?? DefaultLookbackSessions, MinLookbackSessions, MaxLookbackSessions);

    /// <summary>Completed trades that finished before the target date, by local date, and entered before it too.</summary>
    public static IReadOnlyList<Trade> EligibleTrades(IEnumerable<Trade> trades, DateOnly target, string timeZoneId)
    {
        var zone = TimeZoneCatalog.Resolve(timeZoneId);
        return trades
            .Where(trade => trade.ExitUtc.HasValue && trade.Status.Equals("closed", StringComparison.OrdinalIgnoreCase))
            .Where(trade => JournalFilter.TradeDate(trade, zone) < target && LocalDate(trade.EntryUtc, zone) < target)
            .ToArray();
    }

    public static NextDayBriefStats Build(NextDayBriefInput input)
    {
        var zone = TimeZoneCatalog.Resolve(input.TimeZoneId);
        var trades = EligibleTrades(input.Trades, input.TargetDate, input.TimeZoneId);
        var days = DailyTradeAggregation.Build(trades, input.TimeZoneId).Where(day => day.CompletedTrades.Count > 0).ToArray();
        var lookback = ClampLookback(input.LookbackSessions);
        var recent = days.TakeLast(lookback).ToArray();
        var firstRecent = recent.Length > 0 ? recent[0].Date : input.TargetDate;
        var baselineStart = firstRecent.AddDays(-Math.Max(1, input.BaselineCalendarDays));
        var baseline = days.Where(day => day.Date < firstRecent && day.Date >= baselineStart).ToArray();

        var recentWindow = Window("recent", recent, input, zone);
        var baselineWindow = Window("baseline", baseline, input, zone);
        var allTimeWindow = Window("all_time", days, input, zone);
        var streak = Streak(days);
        var marketDays = input.MarketDays.Where(day => day.TradeDate < input.TargetDate).ToArray();

        return new NextDayBriefStats
        {
            TargetDate = input.TargetDate,
            RecentSessions = recent,
            Recent = recentWindow,
            Baseline = baselineWindow,
            AllTime = allTimeWindow,
            Signals = Signals(recentWindow, baselineWindow, recent, input, streak),
            Cohorts = Cohorts(days, trades, marketDays, input, zone, streak),
            StreakAtTarget = streak,
            HasMarketDays = marketDays.Length > 0,
            Trades = trades,
        };
    }

    public static decimal? BreakEvenWinRate(decimal? averageWin, decimal? averageLoss)
    {
        if (averageWin is not { } win || averageLoss is not { } loss) return null;
        var lossSize = Math.Abs(loss);
        return win + lossSize == 0m ? null : lossSize / (win + lossSize);
    }

    public static string ReliabilityFor(string unit, int sampleSize) => unit == "trade"
        ? sampleSize >= UsableTrades ? CohortReliability.Usable : sampleSize >= WeakTrades ? CohortReliability.Weak : CohortReliability.TooSmall
        : sampleSize >= UsableSessions ? CohortReliability.Usable : sampleSize >= WeakSessions ? CohortReliability.Weak : CohortReliability.TooSmall;

    internal static BehaviorWindow Window(string name, IReadOnlyList<DailyTradeSummary> days, NextDayBriefInput input, TimeZoneInfo zone)
    {
        var trades = days.SelectMany(day => day.CompletedTrades).ToArray();
        var winners = trades.Where(trade => trade.NetPnl > 0m).ToArray();
        var losers = trades.Where(trade => trade.NetPnl < 0m).ToArray();
        decimal? averageWin = winners.Length > 0 ? winners.Average(trade => trade.NetPnl) : null;
        decimal? averageLoss = losers.Length > 0 ? losers.Average(trade => trade.NetPnl) : null;
        var giveBacks = days.Select(GiveBack).OfType<decimal>().ToArray();
        return new BehaviorWindow
        {
            Name = name,
            From = days.Count > 0 ? days[0].Date : null,
            To = days.Count > 0 ? days[^1].Date : null,
            Sessions = days.Count,
            Trades = trades.Length,
            GreenSessions = days.Count(day => day.RealizedNetPnl > 0m),
            NetPnl = trades.Sum(trade => trade.NetPnl),
            MedianTradesPerSession = days.Count > 0 ? Median(days.Select(day => (decimal)day.CompletedTrades.Count)) : null,
            WinRate = trades.Length > 0 ? winners.Length / (decimal)trades.Length : null,
            AverageWin = averageWin,
            AverageLoss = averageLoss,
            ExpectancyPerTrade = trades.Length > 0 ? trades.Average(trade => trade.NetPnl) : null,
            BreakEvenWinRate = BreakEvenWinRate(averageWin, averageLoss),
            MedianWinnerPoints = winners.Length > 0 ? Median(winners.Select(trade => trade.GrossPoints)) : null,
            MedianLoserPoints = losers.Length > 0 ? Median(losers.Select(trade => trade.GrossPoints)) : null,
            MedianWinner = winners.Length > 0 ? Median(winners.Select(trade => trade.NetPnl)) : null,
            MedianLoser = losers.Length > 0 ? Median(losers.Select(trade => trade.NetPnl)) : null,
            LargestLoss = losers.Length > 0 ? losers.Min(trade => trade.NetPnl) : null,
            AverageContracts = trades.Length > 0 ? (decimal)trades.Average(trade => trade.Quantity) : null,
            MedianFirstEntry = MedianTime(days.Select(day => TimeOnly.FromDateTime(Local(day.CompletedTrades.Min(trade => trade.EntryUtc), zone)))),
            MedianLastExit = MedianTime(days.Select(day => TimeOnly.FromDateTime(Local(day.CompletedTrades.Max(trade => trade.ExitUtc!.Value), zone)))),
            RevengeSessions = days.Count(day => TradeSequence.Build(day.CompletedTrades, input.Limits).Any(fact => fact.QuickReentryAfterLoss)),
            MaxLossSessions = input.Limits.MaxDailyLoss is { } maxLoss
                ? days.Count(day => TradeSequence.FirstCrossing(TradeSequence.ExitOrder(day.CompletedTrades), running => running <= -maxLoss).HasValue)
                : 0,
            MedianGiveBack = giveBacks.Length > 0 ? Median(giveBacks) : null,
            RCoverage = trades.Count(trade => trade.RMultiple.HasValue),
            ReviewedTrades = trades.Count(trade => input.Annotations.TryGetValue(trade.ReviewKey, out var review) && review.HasContent),
        };
    }

    private static IReadOnlyList<BehaviorSignal> Signals(BehaviorWindow recent, BehaviorWindow baseline, IReadOnlyList<DailyTradeSummary> recentDays, NextDayBriefInput input, int streak)
    {
        var signals = new List<BehaviorSignal>();
        if (recent.Sessions == 0) return signals;
        var hasBaseline = baseline.Sessions > 0;

        if (hasBaseline && recent.MedianTradesPerSession is { } rt && baseline.MedianTradesPerSession is { } bt
            && rt >= bt * TradesPerSessionRatio && rt >= bt + TradesPerSessionMinimumIncrease)
            signals.Add(new("signal:trades_per_session_up", "More trades per session than usual", Number(rt), Number(bt), "medium"));

        if (hasBaseline && recent.AverageContracts is { } rc && baseline.AverageContracts is { } bc && bc > 0m && rc >= bc * SizeRatio)
            signals.Add(new("signal:size_up", "Larger average size than usual", Number(rc) + " contracts", Number(bc) + " contracts", "high"));

        if (recent.RevengeSessions >= RevengeSessionsThreshold)
            signals.Add(new("signal:revenge_reentries", $"Quick re-entries within {input.Limits.RevengeWindowMinutes} min of a losing exit",
                $"{recent.RevengeSessions} of {recent.Sessions} sessions", hasBaseline ? $"{baseline.RevengeSessions} of {baseline.Sessions} sessions" : "n/a", "high"));

        if (input.Limits.MaxDailyLoss is { } maxLoss && recent.MaxLossSessions > 0)
            signals.Add(new("signal:max_loss_hit", $"Max daily loss ({Money(maxLoss)}) reached",
                $"{recent.MaxLossSessions} of {recent.Sessions} sessions", hasBaseline ? $"{baseline.MaxLossSessions} of {baseline.Sessions} sessions" : "n/a", "high"));

        if (hasBaseline && recent.MedianFirstEntry is { } rf && baseline.MedianFirstEntry is { } bf && (bf - rf).TotalMinutes >= EarlierEntryMinutes && rf < bf)
            signals.Add(new("signal:entries_earlier", "First entry earlier than usual", Clock(rf), Clock(bf), "low"));

        if (hasBaseline && recent.MedianLastExit is { } rl && baseline.MedianLastExit is { } bl && rl > bl && (rl - bl).TotalMinutes >= LaterExitMinutes)
            signals.Add(new("signal:exits_later", "Trading later into the session than usual", Clock(rl), Clock(bl), "medium"));

        if (recent.Trades >= BelowBreakEvenMinimumTrades && recent.WinRate is { } winRate && recent.BreakEvenWinRate is { } breakEven && winRate < breakEven)
            signals.Add(new("signal:below_break_even", "Win rate below the break-even win rate for this payoff",
                $"{Percent(winRate)} win rate vs {Percent(breakEven)} needed", baseline.WinRate is { } bw && baseline.BreakEvenWinRate is { } bb ? $"{Percent(bw)} vs {Percent(bb)} needed" : "n/a", "high"));

        if (hasBaseline && recent.LargestLoss is { } largest && baseline.AverageLoss is { } averageLoss && averageLoss < 0m && largest <= averageLoss * OutsizedLoserRatio)
            signals.Add(new("signal:outsized_loser", "An outsized loser in the recent sessions", Money(largest), $"average loss {Money(averageLoss)}", "high"));

        if (hasBaseline && recent.MedianGiveBack is { } rg && rg > 0m && baseline.MedianGiveBack is { } bg && rg >= bg * GiveBackRatio)
            signals.Add(new("signal:give_back_up", "Handing back more of the day's peak than usual", Money(rg), Money(bg), "medium"));

        var lapsed = recentDays.Reverse().TakeWhile(day => !day.CompletedTrades.Any(trade => input.Annotations.TryGetValue(trade.ReviewKey, out var review) && review.HasContent)).Count();
        if (lapsed >= ReviewsLapsedSessions)
            signals.Add(new("signal:reviews_lapsed", "No trade reviews written recently", $"last {lapsed} sessions unreviewed", "n/a", "low"));

        if (-streak >= RedStreakThreshold)
            signals.Add(new("signal:red_streak", "Red-session streak", $"{-streak} red sessions in a row", "n/a", "medium"));

        return signals;
    }

    private static IReadOnlyList<BriefCohort> Cohorts(IReadOnlyList<DailyTradeSummary> days, IReadOnlyList<Trade> trades, IReadOnlyList<MarketDayFeature> marketDays,
        NextDayBriefInput input, TimeZoneInfo zone, int streak)
    {
        var cohorts = new List<BriefCohort>();
        var weekday = input.TargetDate.DayOfWeek;
        cohorts.Add(SessionCohort("cohort:weekday", $"Your {weekday} sessions", days.Where(day => day.Date.DayOfWeek == weekday)));

        var previous = new Dictionary<DateOnly, DailyTradeSummary[]>();
        for (var index = 0; index < days.Count; index++) previous[days[index].Date] = days.Take(index).ToArray();
        IEnumerable<DailyTradeSummary> After(Func<DailyTradeSummary[], bool> condition) =>
            days.Where(day => previous[day.Date] is { Length: > 0 } before && condition(before));

        if (streak <= -RedStreakThreshold)
            cohorts.Add(SessionCohort("cohort:after_red_streak", $"Sessions after {RedStreakThreshold}+ red sessions in a row",
                After(before => RedRun(before) >= RedStreakThreshold)));
        else if (streak < 0)
            cohorts.Add(SessionCohort("cohort:after_red", "Sessions after a red session", After(before => before[^1].RealizedNetPnl < 0m)));
        else if (streak > 0)
            cohorts.Add(SessionCohort("cohort:after_green", "Sessions after a green session", After(before => before[^1].RealizedNetPnl > 0m)));

        if (input.Limits.MaxDailyLoss is { } maxLoss && days.Count > 0 && HitMaxLoss(days[^1], maxLoss))
            cohorts.Add(SessionCohort("cohort:after_max_loss", "Sessions after a session that hit the max daily loss",
                After(before => HitMaxLoss(before[^1], maxLoss))));

        if (marketDays.Count > 0)
        {
            var byDate = marketDays.GroupBy(day => day.TradeDate).ToDictionary(group => group.Key, group => group.First());
            foreach (var type in Enum.GetValues<MarketType>())
            {
                var matching = days.Where(day => byDate.TryGetValue(day.Date, out var market) && market.MarketType == type).ToArray();
                cohorts.Add(SessionCohort($"cohort:market_type_{Slug(type.ToString())}", $"Your sessions on {MarketTypeLabel(type)} days", matching));
            }
            foreach (var gap in Enum.GetValues<MarketDirection>())
            {
                var matching = days.Where(day => byDate.TryGetValue(day.Date, out var market) && market.GapDirection == gap).ToArray();
                cohorts.Add(SessionCohort($"cohort:gap_{GapSlug(gap)}", $"Your sessions on {GapLabel(gap)} days", matching));
            }
        }

        var hourStart = (days.Count > 0 ? days[^1].Date : input.TargetDate).AddDays(-HourCohortCalendarDays);
        var recentTrades = trades.Where(trade => JournalFilter.TradeDate(trade, zone) >= hourStart).ToArray();
        foreach (var bucket in recentTrades.GroupBy(trade => HourBucket(Local(trade.EntryUtc, zone))).OrderBy(group => group.Key))
        {
            var items = bucket.ToArray();
            var wins = items.Count(trade => trade.NetPnl > 0m);
            cohorts.Add(new BriefCohort
            {
                Key = "cohort:hour_" + bucket.Key.ToString("HHmm", CultureInfo.InvariantCulture),
                Label = $"Trades entered {bucket.Key:HH\\:mm}–{bucket.Key.AddMinutes(30):HH\\:mm} (last {HourCohortCalendarDays} days)",
                Unit = "trade",
                Trades = items.Length,
                Sessions = items.Select(trade => JournalFilter.TradeDate(trade, zone)).Distinct().Count(),
                NetPnl = items.Sum(trade => trade.NetPnl),
                WinRate = wins / (decimal)items.Length,
                Reliability = ReliabilityFor("trade", items.Length),
            });
        }
        return cohorts;
    }

    private static BriefCohort SessionCohort(string key, string label, IEnumerable<DailyTradeSummary> source)
    {
        var days = source.ToArray();
        var green = days.Count(day => day.RealizedNetPnl > 0m);
        var interval = days.Length > 0 ? ProbabilityMath.WilsonInterval(green, days.Length) : null;
        return new BriefCohort
        {
            Key = key,
            Label = label,
            Sessions = days.Length,
            Trades = days.Sum(day => day.CompletedTrades.Count),
            GreenRate = days.Length > 0 ? green / (decimal)days.Length : null,
            GreenLower = interval?.Lower,
            GreenUpper = interval?.Upper,
            AverageNetPerSession = days.Length > 0 ? days.Average(day => day.RealizedNetPnl) : null,
            AverageTradesPerSession = days.Length > 0 ? (decimal)days.Average(day => day.CompletedTrades.Count) : null,
            NetPnl = days.Sum(day => day.RealizedNetPnl),
            Reliability = ReliabilityFor("session", days.Length),
        };
    }

    private static int RedRun(IReadOnlyList<DailyTradeSummary> before)
    {
        var run = 0;
        for (var index = before.Count - 1; index >= 0 && before[index].RealizedNetPnl < 0m; index--) run++;
        return run;
    }

    /// <summary>Sessions in the current streak up to the target: positive green, negative red, zero after a flat session or none.</summary>
    internal static int Streak(IReadOnlyList<DailyTradeSummary> days)
    {
        if (days.Count == 0) return 0;
        var sign = Math.Sign(days[^1].RealizedNetPnl);
        if (sign == 0) return 0;
        var count = 0;
        for (var index = days.Count - 1; index >= 0 && Math.Sign(days[index].RealizedNetPnl) == sign; index--) count++;
        return sign * count;
    }

    private static bool HitMaxLoss(DailyTradeSummary day, decimal maxLoss) =>
        TradeSequence.FirstCrossing(TradeSequence.ExitOrder(day.CompletedTrades), running => running <= -maxLoss).HasValue;

    private static decimal? GiveBack(DailyTradeSummary day)
    {
        decimal running = 0m, peak = 0m;
        foreach (var trade in TradeSequence.ExitOrder(day.CompletedTrades))
        {
            running += trade.NetPnl;
            peak = Math.Max(peak, running);
        }
        return DayStatistics.GiveBackFrom(peak, day.RealizedNetPnl);
    }

    internal static TimeOnly HourBucket(DateTime local) => new(local.Hour, local.Minute < 30 ? 0 : 30);

    public static string MarketTypeLabel(MarketType type) => type switch
    {
        MarketType.StrongTrend => "strong trend",
        MarketType.WeakTrend => "weak trend",
        _ => "range",
    };

    private static string GapSlug(MarketDirection gap) => gap switch { MarketDirection.Up => "up", MarketDirection.Down => "down", _ => "none" };

    private static string GapLabel(MarketDirection gap) => gap switch { MarketDirection.Up => "gap-up", MarketDirection.Down => "gap-down", _ => "no-gap" };

    private static string Slug(string value) => string.Concat(value.Select((c, i) => char.IsUpper(c) && i > 0 ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    internal static decimal Median(IEnumerable<decimal> source)
    {
        var values = source.OrderBy(value => value).ToArray();
        if (values.Length == 0) return 0m;
        var middle = values.Length / 2;
        return values.Length % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2m;
    }

    private static TimeOnly? MedianTime(IEnumerable<TimeOnly> source)
    {
        var values = source.ToArray();
        if (values.Length == 0) return null;
        var minutes = Median(values.Select(value => (decimal)value.ToTimeSpan().TotalMinutes));
        return TimeOnly.FromTimeSpan(TimeSpan.FromMinutes((double)Math.Round(minutes)));
    }

    private static DateOnly LocalDate(DateTimeOffset utc, TimeZoneInfo zone) => DateOnly.FromDateTime(Local(utc, zone));

    private static DateTime Local(DateTimeOffset utc, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(utc, zone).DateTime;

    public static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    public static string Number(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    public static string Percent(decimal value) => (value * 100m).ToString("0", CultureInfo.InvariantCulture) + "%";

    public static string Clock(TimeOnly value) => value.ToString("HH:mm", CultureInfo.InvariantCulture);
}
