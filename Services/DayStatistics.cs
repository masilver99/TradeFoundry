using System.Globalization;
using TradeFoundry.Core;

namespace TradeFoundry.Services;

/// <summary>What the day statistics are built from.</summary>
public sealed class DayStatisticsInput
{
    public DateOnly Date { get; init; }
    /// <summary>The day's completed trades, as the page shows them.</summary>
    public IReadOnlyList<Trade> DayTrades { get; init; } = Array.Empty<Trade>();
    public int OpenTradeCount { get; init; }
    /// <summary>Every trading day in the current journal filter, used for comparisons and cross-day charts.</summary>
    public IReadOnlyList<DailyTradeSummary> History { get; init; } = Array.Empty<DailyTradeSummary>();
    public IReadOnlyDictionary<DateOnly, DailyRating> Ratings { get; init; } = new Dictionary<DateOnly, DailyRating>();
    public DailyLimitSettings Limits { get; init; } = new();
    public string TimeZoneId { get; init; } = "UTC";
    /// <summary>The review annotations of the day's trades by review key; the process and mistake checks read them.</summary>
    public IReadOnlyDictionary<string, TradeReviewAnnotation> Annotations { get; init; } = new Dictionary<string, TradeReviewAnnotation>();
    /// <summary>Classified market days for <see cref="MarketSymbol"/>, through the selected day.</summary>
    public IReadOnlyList<MarketDayFeature> MarketDays { get; init; } = Array.Empty<MarketDayFeature>();
    /// <summary>The market the day was compared with, such as ES/MES.</summary>
    public string MarketSymbol { get; init; } = string.Empty;
}

/// <summary>Headline numbers for one day's completed trades.</summary>
public sealed class DayScorecard
{
    public int TradeCount { get; init; }
    public int OpenTradeCount { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
    public decimal NetPnl { get; init; }
    public decimal GrossPnl { get; init; }
    public decimal Fees { get; init; }
    public decimal? WinRate { get; init; }
    /// <summary>Summed winners over summed losers; null when the day has no losing trade.</summary>
    public decimal? ProfitFactor { get; init; }
    public decimal? AverageWin { get; init; }
    public decimal? AverageLoss { get; init; }
    public decimal? LargestWin { get; init; }
    public decimal? LargestLoss { get; init; }
    /// <summary>Summed R multiple of the trades that carry one.</summary>
    public decimal? TotalR { get; init; }
    public int RCoverage { get; init; }
    /// <summary>Fees as a percentage of gross P&amp;L magnitude; null when gross is zero.</summary>
    public decimal? FeesPercentOfGross { get; init; }
    public DateTime? FirstEntryLocal { get; init; }
    public DateTime? LastExitLocal { get; init; }
    /// <summary>Time with at least one position open; overlapping positions are counted once.</summary>
    public TimeSpan TimeInMarket { get; init; }
}

/// <summary>One step of the day's realized equity: the start, then one point per exit.</summary>
public sealed record DayEquityPoint(DateTime LocalTime, decimal Cumulative, decimal? TradePnl, string Label);

/// <param name="Tone">good, bad, warn, or neutral.</param>
public sealed record DayComparison(string Key, string Label, string Value, string Detail, string Tone);

/// <param name="Tone">warn, ok, or info.</param>
public sealed record DayFlag(string Key, string Title, string Detail, string Tone);

public sealed record TradeNumberBucket(string Label, int Number, int TradeCount, decimal AveragePnl, decimal WinRate, decimal? TodayPnl);

/// <summary>One completed trade of the selected day: its net result and how far it went against the position.</summary>
/// <param name="Mae">Position MAE in currency, when recorded.</param>
public sealed record DayTradeHeat(int Number, string Label, DateTime EntryLocal, DateTime ExitLocal, decimal NetPnl, decimal? Mae);

public sealed record DayPoint(DateOnly Date, int TradeCount, decimal NetPnl, int? Rating);

public sealed record GreenDayRollingPoint(DateOnly Date, int WindowDayCount, decimal GreenRate);

public sealed class GreenDayStats
{
    public int DayCount { get; init; }
    public int GreenDays { get; init; }
    public int RedDays { get; init; }
    public decimal? GreenRate { get; init; }
    public decimal? AverageGreen { get; init; }
    /// <summary>The average losing day, as a positive amount.</summary>
    public decimal? AverageRed { get; init; }
    public decimal? PayoffRatio { get; init; }
    public decimal? WorstRed { get; init; }
    /// <summary>How many average green days the worst red day erased.</summary>
    public decimal? WorstRedInGreenDays { get; init; }
    /// <summary>Positive for consecutive green days ending on the selected day, negative for red.</summary>
    public int StreakAtDate { get; init; }
    public IReadOnlyList<GreenDayRollingPoint> Rolling { get; init; } = Array.Empty<GreenDayRollingPoint>();
}

/// <summary>Average cumulative realized P&amp;L through the session, with the selected day's curve.</summary>
public sealed class SessionCurve
{
    public int SlotMinutes { get; init; }
    public IReadOnlyList<string> Labels { get; init; } = Array.Empty<string>();
    public IReadOnlyList<decimal> Average { get; init; } = Array.Empty<decimal>();
    public IReadOnlyList<decimal?> Today { get; init; } = Array.Empty<decimal?>();
    public int DayCount { get; init; }
}

public sealed class DayStatisticsReport
{
    public DateOnly Date { get; init; }
    public DayScorecard Scorecard { get; init; } = new();
    public IReadOnlyList<DayEquityPoint> Equity { get; init; } = Array.Empty<DayEquityPoint>();
    /// <summary>The highest realized P&amp;L reached during the day; never below zero.</summary>
    public decimal Peak { get; init; }
    public DateTime? PeakLocalTime { get; init; }
    /// <summary>Peak minus the close: profit handed back after the day's high point.</summary>
    public decimal GiveBack { get; init; }
    /// <summary>The day's estimated low including open-trade MAE, when any trade carries MAE.</summary>
    public DailyHeatDay? Heat { get; init; }
    public int ComparisonDayCount { get; init; }
    public IReadOnlyList<DayComparison> Comparisons { get; init; } = Array.Empty<DayComparison>();
    public IReadOnlyList<DayFlag> Flags { get; init; } = Array.Empty<DayFlag>();
    public DailyLimitSettings Limits { get; init; } = new();
    public IReadOnlyList<TradeNumberBucket> TradeNumbers { get; init; } = Array.Empty<TradeNumberBucket>();
    public GreenDayStats GreenDays { get; init; } = new();
    public IReadOnlyList<DayPoint> Days { get; init; } = Array.Empty<DayPoint>();
    public SessionCurve Session { get; init; } = new();
    /// <summary>The selected day's completed trades in entry order, with each trade's MAE.</summary>
    public IReadOnlyList<DayTradeHeat> TradeHeat { get; init; } = Array.Empty<DayTradeHeat>();
    public bool HasTrades => Scorecard.TradeCount > 0;
}

/// <summary>
/// Builds the day report card: the day's own numbers, how they compare with the journal's
/// earlier trading days, behavior flags, and the cross-day charts with the selected day marked.
/// </summary>
public static class DayStatistics
{
    public const int MinimumComparisonDays = 5;
    public const int TradeNumberCap = 10;
    public const int GreenDayWindow = 20;
    public const int SessionSlotMinutes = 15;
    /// <summary>A loss this far beyond 1R counts as going past the stop, leaving room for a tick of slippage.</summary>
    public const decimal BeyondStopR = -1.1m;
    /// <summary>Market-day averages need this many earlier days of the same kind.</summary>
    public const int MinimumMarketDays = 3;
    /// <summary>The shortest run of losing trades worth calling out.</summary>
    public const int LosingStreakLength = 3;

    public static DayStatisticsReport Build(DayStatisticsInput input)
    {
        var timeZone = TimeZoneCatalog.Resolve(input.TimeZoneId);
        var trades = input.DayTrades
            .Where(trade => trade.ExitUtc.HasValue)
            .OrderBy(trade => trade.EntryUtc).ThenBy(trade => trade.Sequence).ThenBy(trade => trade.Id)
            .ToArray();
        var byExit = trades.OrderBy(trade => trade.ExitUtc).ThenBy(trade => trade.Sequence).ThenBy(trade => trade.Id).ToArray();
        var history = input.History.Where(day => day.CompletedTradeCount > 0).OrderBy(day => day.Date).ToArray();
        // Comparisons use only earlier days, so a past day reads as it did then and does not shift as later days are added.
        var earlier = history.Where(day => day.Date < input.Date).ToArray();
        var others = history.Where(day => day.Date != input.Date).ToArray();
        var today = new DailyTradeSummary { Date = input.Date, CompletedTrades = trades };

        var equity = BuildEquity(trades, byExit, timeZone);
        var (peak, peakUtc) = Peak(byExit);
        var net = trades.Sum(trade => trade.NetPnl);
        var heat = trades.Length == 0 ? null : DailyHeatMetrics.BuildDay(today);
        var giveBack = GiveBackFrom(peak, net) ?? 0m;

        // The cross-day views always include the selected day, even when the page reached it outside the filter.
        var daysWithToday = trades.Length == 0
            ? history
            : others.Append(today).OrderBy(day => day.Date).ToArray();

        return new DayStatisticsReport
        {
            Date = input.Date,
            Scorecard = BuildScorecard(trades, input.OpenTradeCount, timeZone),
            Equity = equity,
            Peak = peak,
            PeakLocalTime = peakUtc.HasValue ? Local(peakUtc.Value, timeZone) : null,
            GiveBack = giveBack,
            Heat = heat is { MaeObservedTradeCount: > 0 } ? heat : null,
            ComparisonDayCount = earlier.Length,
            Comparisons = trades.Length == 0 ? Array.Empty<DayComparison>() : BuildComparisons(trades, net, peak, giveBack, earlier, input),
            Flags = trades.Length == 0 ? Array.Empty<DayFlag>() : BuildFlags(trades, byExit, peakUtc, peak, net, earlier, input, timeZone),
            Limits = input.Limits,
            TradeNumbers = BuildTradeNumbers(daysWithToday, trades),
            GreenDays = BuildGreenDays(daysWithToday, input.Date),
            Days = daysWithToday.Select(day => new DayPoint(day.Date, day.CompletedTradeCount, day.RealizedNetPnl, input.Ratings.GetValueOrDefault(day.Date)?.Rating)).ToArray(),
            Session = BuildSession(daysWithToday, input.Date, timeZone),
            TradeHeat = BuildTradeHeat(trades, timeZone)
        };
    }

    private static DayScorecard BuildScorecard(Trade[] trades, int openCount, TimeZoneInfo timeZone)
    {
        var wins = trades.Where(trade => trade.NetPnl > 0m).Select(trade => trade.NetPnl).ToArray();
        var losses = trades.Where(trade => trade.NetPnl < 0m).Select(trade => trade.NetPnl).ToArray();
        var gross = trades.Sum(trade => trade.GrossPnl);
        var fees = trades.Sum(trade => trade.Fees);
        var rValues = trades.Where(trade => trade.RMultiple.HasValue).Select(trade => trade.RMultiple!.Value).ToArray();
        return new DayScorecard
        {
            TradeCount = trades.Length,
            OpenTradeCount = openCount,
            Wins = wins.Length,
            Losses = losses.Length,
            NetPnl = trades.Sum(trade => trade.NetPnl),
            GrossPnl = gross,
            Fees = fees,
            WinRate = trades.Length > 0 ? 100m * wins.Length / trades.Length : null,
            ProfitFactor = losses.Length > 0 ? wins.Sum() / Math.Abs(losses.Sum()) : null,
            AverageWin = wins.Length > 0 ? wins.Average() : null,
            AverageLoss = losses.Length > 0 ? losses.Average() : null,
            LargestWin = wins.Length > 0 ? wins.Max() : null,
            LargestLoss = losses.Length > 0 ? losses.Min() : null,
            TotalR = rValues.Length > 0 ? rValues.Sum() : null,
            RCoverage = rValues.Length,
            FeesPercentOfGross = gross != 0m ? 100m * fees / Math.Abs(gross) : null,
            FirstEntryLocal = trades.Length > 0 ? Local(trades.Min(trade => trade.EntryUtc), timeZone) : null,
            LastExitLocal = trades.Length > 0 ? Local(trades.Max(trade => trade.ExitUtc!.Value), timeZone) : null,
            TimeInMarket = TimeInMarket(trades)
        };
    }

    private static TimeSpan TimeInMarket(IEnumerable<Trade> trades)
    {
        var total = TimeSpan.Zero;
        DateTimeOffset? start = null, end = null;
        foreach (var trade in trades.OrderBy(trade => trade.EntryUtc))
        {
            var exit = trade.ExitUtc!.Value;
            if (end is null || trade.EntryUtc > end)
            {
                if (start.HasValue) total += end!.Value - start.Value;
                start = trade.EntryUtc;
                end = exit;
            }
            else if (exit > end) end = exit;
        }
        if (start.HasValue) total += end!.Value - start.Value;
        return total < TimeSpan.Zero ? TimeSpan.Zero : total;
    }

    private static DayEquityPoint[] BuildEquity(Trade[] trades, Trade[] byExit, TimeZoneInfo timeZone)
    {
        if (trades.Length == 0) return Array.Empty<DayEquityPoint>();
        var points = new List<DayEquityPoint> { new(Local(trades[0].EntryUtc, timeZone), 0m, null, "Start") };
        var running = 0m;
        foreach (var trade in byExit)
        {
            running += trade.NetPnl;
            points.Add(new DayEquityPoint(Local(trade.ExitUtc!.Value, timeZone), running, trade.NetPnl, $"{trade.Symbol} {trade.Direction}".Trim()));
        }
        return points.ToArray();
    }

    /// <summary>The highest realized running P&amp;L and the first exit that reached it; zero and null when the day never went green.</summary>
    private static (decimal Peak, DateTimeOffset? At) Peak(IEnumerable<Trade> byExit)
    {
        var running = 0m;
        var peak = 0m;
        DateTimeOffset? at = null;
        foreach (var trade in byExit)
        {
            running += trade.NetPnl;
            if (running > peak)
            {
                peak = running;
                at = trade.ExitUtc;
            }
        }
        return (peak, at);
    }

    private static DayComparison[] BuildComparisons(Trade[] trades, decimal net, decimal peak, decimal giveBack, DailyTradeSummary[] others, DayStatisticsInput input)
    {
        if (others.Length < MinimumComparisonDays) return Array.Empty<DayComparison>();
        var items = new List<DayComparison>();

        var otherNets = others.Select(day => day.RealizedNetPnl).ToArray();
        var netPercentile = Percentile(net, otherNets);
        items.Add(Extreme(net, otherNets) switch
        {
            < 0 => new DayComparison("net", "Net P&L", "Worst yet", $"below all {others.Length:N0} earlier trading days", "bad"),
            > 0 => new DayComparison("net", "Net P&L", "Best yet", $"above all {others.Length:N0} earlier trading days", "good"),
            _ => new DayComparison("net", "Net P&L", $"{Ordinal(netPercentile)} percentile", $"of {others.Length:N0} earlier trading days",
                netPercentile >= 80 ? "good" : netPercentile <= 20 ? "bad" : "neutral")
        });

        var medianCount = Median(others.Select(day => (decimal)day.CompletedTradeCount));
        if (medianCount > 0m)
        {
            var ratio = trades.Length / medianCount;
            items.Add(new DayComparison("trades", "Trade count", $"{ratio.ToString("0.0", CultureInfo.InvariantCulture)}× your median",
                $"median {medianCount.ToString("0.#", CultureInfo.InvariantCulture)} trades a day",
                ratio >= 2m ? "warn" : "neutral"));
        }

        if (net < 0m)
        {
            var red = others.Where(day => day.RealizedNetPnl < 0m).Select(day => -day.RealizedNetPnl).ToArray();
            if (red.Length > 0)
            {
                var share = Percentile(-net, red);
                items.Add(Extreme(-net, red) > 0
                    ? new DayComparison("size", "Loss size", "Largest yet", $"bigger than all {red.Length:N0} earlier red days", "bad")
                    : new DayComparison("size", "Loss size", $"Larger than {share:0}%", $"of your {red.Length:N0} earlier red days", share >= 80 ? "bad" : "neutral"));
            }
        }
        else if (net > 0m)
        {
            var green = others.Where(day => day.RealizedNetPnl > 0m).Select(day => day.RealizedNetPnl).ToArray();
            if (green.Length > 0)
            {
                var share = Percentile(net, green);
                items.Add(Extreme(net, green) > 0
                    ? new DayComparison("size", "Win size", "Largest yet", $"bigger than all {green.Length:N0} earlier green days", "good")
                    : new DayComparison("size", "Win size", $"Larger than {share:0}%", $"of your {green.Length:N0} earlier green days", share >= 80 ? "good" : "neutral"));
            }
        }

        if (peak > 0m)
        {
            var otherGiveBacks = others.Select(day => GiveBack(day)).Where(value => value.HasValue).Select(value => value!.Value).ToArray();
            if (otherGiveBacks.Length >= MinimumComparisonDays)
            {
                var share = Percentile(giveBack, otherGiveBacks);
                items.Add(Extreme(giveBack, otherGiveBacks) > 0
                    ? new DayComparison("giveback", "Give-back", "Most yet", $"more than all {otherGiveBacks.Length:N0} earlier days that went green", "warn")
                    : new DayComparison("giveback", "Give-back", $"More than {share:0}%", $"of {otherGiveBacks.Length:N0} earlier days that went green", share >= 80 ? "warn" : "neutral"));
            }
        }

        var todayR = trades.Where(trade => trade.RMultiple.HasValue).Select(trade => trade.RMultiple!.Value).ToArray();
        if (todayR.Length > 0)
        {
            var otherR = others
                .Select(day => day.CompletedTrades.Where(trade => trade.RMultiple.HasValue).Select(trade => trade.RMultiple!.Value).ToArray())
                .Where(values => values.Length > 0)
                .Select(values => values.Sum())
                .ToArray();
            if (otherR.Length >= MinimumComparisonDays)
            {
                var percentile = Percentile(todayR.Sum(), otherR);
                items.Add(Extreme(todayR.Sum(), otherR) switch
                {
                    < 0 => new DayComparison("r", "Total R", "Lowest yet", $"below all {otherR.Length:N0} earlier days with R", "bad"),
                    > 0 => new DayComparison("r", "Total R", "Highest yet", $"above all {otherR.Length:N0} earlier days with R", "good"),
                    _ => new DayComparison("r", "Total R", $"{Ordinal(percentile)} percentile", $"of {otherR.Length:N0} earlier days with R",
                        percentile >= 80 ? "good" : percentile <= 20 ? "bad" : "neutral")
                });
            }
        }

        AddHoldTime(items, trades, others);
        AddAverageLoss(items, trades, others);
        AddBiggestLoss(items, trades, others);
        AddContracts(items, trades, others);
        AddFees(items, trades, others);
        AddMarketDay(items, others, input);
        return items.ToArray();
    }

    /// <summary>How much longer losers were held than winners, against the same ratio on earlier days.</summary>
    private static void AddHoldTime(List<DayComparison> items, Trade[] trades, DailyTradeSummary[] others)
    {
        if (HoldRatio(trades) is not { } ratio) return;
        var usual = others.Select(day => HoldRatio(day.CompletedTrades)).Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        var hasUsual = usual.Length >= MinimumComparisonDays;
        var median = hasUsual ? Median(usual) : 0m;
        var detail = hasUsual
            ? $"usually {Times(median)} on {usual.Length:N0} earlier days"
            : $"median winner {Duration(MedianHold(trades.Where(trade => trade.NetPnl > 0m)))} · loser {Duration(MedianHold(trades.Where(trade => trade.NetPnl < 0m)))}";
        var tone = ratio <= 1m ? "good" : ratio >= 1.5m && (!hasUsual || ratio >= median * 1.25m) ? "warn" : "neutral";
        items.Add(new DayComparison("hold", "Hold time", $"Losers {Times(ratio)} winners", detail, tone));
    }

    /// <summary>Median losing hold over median winning hold; null without both, or when winners closed instantly.</summary>
    private static decimal? HoldRatio(IEnumerable<Trade> trades)
    {
        var list = trades.Where(trade => trade.ExitUtc.HasValue).ToArray();
        var winners = list.Where(trade => trade.NetPnl > 0m).ToArray();
        var losers = list.Where(trade => trade.NetPnl < 0m).ToArray();
        if (winners.Length == 0 || losers.Length == 0) return null;
        var winHold = MedianHold(winners).TotalSeconds;
        if (winHold <= 0) return null;
        return (decimal)(MedianHold(losers).TotalSeconds / winHold);
    }

    private static TimeSpan MedianHold(IEnumerable<Trade> trades)
        => TimeSpan.FromSeconds((double)Median(trades.Select(trade => (decimal)Math.Max(0, (trade.ExitUtc!.Value - trade.EntryUtc).TotalSeconds))));

    /// <summary>The day's average losing trade against earlier days' average losing trade.</summary>
    private static void AddAverageLoss(List<DayComparison> items, Trade[] trades, DailyTradeSummary[] others)
    {
        var losses = trades.Where(trade => trade.NetPnl < 0m).Select(trade => -trade.NetPnl).ToArray();
        if (losses.Length == 0) return;
        var average = losses.Average();
        var earlier = others
            .Select(day => day.CompletedTrades.Where(trade => trade.NetPnl < 0m).Select(trade => -trade.NetPnl).ToArray())
            .Where(values => values.Length > 0)
            .Select(values => values.Average())
            .ToArray();
        if (earlier.Length < MinimumComparisonDays) return;
        var share = Percentile(average, earlier);
        items.Add(Extreme(average, earlier) > 0
            ? new DayComparison("avg-loss", "Average loss", "Largest yet", $"{Money(average)} a losing trade · bigger than all {earlier.Length:N0} earlier days with a loss", "bad")
            : new DayComparison("avg-loss", "Average loss", $"Larger than {share:0}%", $"{Money(average)} a losing trade · of {earlier.Length:N0} earlier days with a loss",
                share >= 80 ? "bad" : share <= 20 ? "good" : "neutral"));
    }

    /// <summary>How much of the day's losing-trade total came from its single worst trade.</summary>
    private static void AddBiggestLoss(List<DayComparison> items, Trade[] trades, DailyTradeSummary[] others)
    {
        if (LargestLossShare(trades) is not { } share) return;
        var losses = trades.Where(trade => trade.NetPnl < 0m).Select(trade => -trade.NetPnl).ToArray();
        var usual = others.Select(day => LargestLossShare(day.CompletedTrades)).Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        var detail = $"{Money(losses.Max())} of {Money(losses.Sum())} lost on losing trades"
            + (usual.Length >= MinimumComparisonDays ? $" · usually {Median(usual):0}%" : string.Empty);
        items.Add(new DayComparison("one-loss", "Biggest loss", $"{share:0}% of all losses", detail, share >= 50m ? "warn" : "neutral"));
    }

    /// <summary>The worst losing trade as a percentage of all losing trades; null with fewer than two losers.</summary>
    private static decimal? LargestLossShare(IEnumerable<Trade> trades)
    {
        var losses = trades.Where(trade => trade.NetPnl < 0m).Select(trade => -trade.NetPnl).ToArray();
        return losses.Length < 2 ? null : 100m * losses.Max() / losses.Sum();
    }

    /// <summary>Average position size against the median of earlier days' averages; shown only when it moved by a quarter or more.</summary>
    private static void AddContracts(List<DayComparison> items, Trade[] trades, DailyTradeSummary[] others)
    {
        var average = (decimal)trades.Average(TradeSequence.Contracts);
        var median = Median(others.Where(day => day.CompletedTrades.Count > 0).Select(day => (decimal)day.CompletedTrades.Average(TradeSequence.Contracts)));
        if (median <= 0m) return;
        var ratio = average / median;
        if (Math.Abs(ratio - 1m) < .25m) return;
        items.Add(new DayComparison("contracts", "Position size", $"{Times(ratio)} your median",
            $"avg {average.ToString("0.#", CultureInfo.CurrentCulture)} contracts · median {median.ToString("0.#", CultureInfo.CurrentCulture)}",
            ratio >= 1.5m ? "warn" : "neutral"));
    }

    /// <summary>Fees as a share of gross P&amp;L, against the median share on earlier days.</summary>
    private static void AddFees(List<DayComparison> items, Trade[] trades, DailyTradeSummary[] others)
    {
        if (FeeShare(trades) is not { } share) return;
        var usual = others.Select(day => FeeShare(day.CompletedTrades)).Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        var hasUsual = usual.Length >= MinimumComparisonDays;
        var median = hasUsual ? Median(usual) : 0m;
        var fees = trades.Sum(trade => trade.Fees);
        items.Add(new DayComparison("fees", "Fees", $"{share:0}% of gross",
            (hasUsual ? $"usually {median:0}% · " : string.Empty) + $"{Money(fees)} in fees",
            share >= 20m && (!hasUsual || share >= median * 1.5m) ? "warn" : "neutral"));
    }

    private static decimal? FeeShare(IEnumerable<Trade> trades)
    {
        var list = trades.ToArray();
        var gross = list.Sum(trade => trade.GrossPnl);
        var fees = list.Sum(trade => trade.Fees);
        return gross == 0m || fees <= 0m ? null : 100m * fees / Math.Abs(gross);
    }

    /// <summary>What kind of market day it was, and how the trader has done on earlier days like it.</summary>
    private static void AddMarketDay(List<DayComparison> items, DailyTradeSummary[] others, DayStatisticsInput input)
    {
        var market = input.MarketDays.FirstOrDefault(day => day.TradeDate == input.Date);
        if (market is null) return;
        var byDate = input.MarketDays.Where(day => day.TradeDate < input.Date).GroupBy(day => day.TradeDate).ToDictionary(group => group.Key, group => group.First());
        var alike = others.Where(day => byDate.TryGetValue(day.Date, out var other) && other.MarketType == market.MarketType).ToArray();
        var parts = new List<string>();
        if (market.VolatilityRegime != VolatilityRegime.Unknown) parts.Add($"{market.VolatilityRegime.ToString().ToLowerInvariant()} volatility");
        if (market.NormalizedRange is { } normalized) parts.Add($"range {normalized.ToString("0.0", CultureInfo.CurrentCulture)}× ATR");
        if (market.HasVwapData) parts.Add($"{market.VwapCrossings:N0} VWAP crosses");
        var tone = "neutral";
        if (alike.Length >= MinimumMarketDays)
        {
            var average = alike.Average(day => day.RealizedNetPnl);
            parts.Add($"you average {Money(average)} on {alike.Length:N0} earlier {MarketTypeNoun(market.MarketType)} days");
            tone = average < 0m ? "warn" : average > 0m ? "good" : "neutral";
        }
        var label = string.IsNullOrWhiteSpace(input.MarketSymbol) ? "Market" : $"Market · {input.MarketSymbol}";
        items.Add(new DayComparison("market", label, MarketTypeLabel(market), string.Join(" · ", parts), tone));
    }

    internal static string MarketTypeLabel(MarketDayFeature day) => day.MarketType switch
    {
        MarketType.Range => "Range day",
        MarketType.StrongTrend => day.Direction == MarketDirection.Down ? "Strong trend down" : "Strong trend up",
        _ => day.Direction == MarketDirection.Down ? "Weak trend down" : "Weak trend up"
    };

    private static string MarketTypeNoun(MarketType type) => type switch
    {
        MarketType.Range => "range",
        MarketType.StrongTrend => "strong-trend",
        _ => "weak-trend"
    };

    /// <summary>Give-back for a day that went green at some point; null for a day that never did.</summary>
    /// <summary>Profit handed back from the day's high, capped at the high: a day that never went green has none,
    /// and losses below flat count against the day, not against give-back.</summary>
    internal static decimal? GiveBackFrom(decimal peak, decimal net) => peak > 0m ? Math.Clamp(peak - net, 0m, peak) : null;

    private static decimal? GiveBack(DailyTradeSummary day)
    {
        var (peak, _) = Peak(day.CompletedTrades.OrderBy(trade => trade.ExitUtc).ThenBy(trade => trade.Sequence));
        return GiveBackFrom(peak, day.RealizedNetPnl);
    }

    private static DayFlag[] BuildFlags(Trade[] trades, Trade[] byExit, DateTimeOffset? peakUtc, decimal peak, decimal net, DailyTradeSummary[] earlier, DayStatisticsInput input, TimeZoneInfo timeZone)
    {
        var limits = input.Limits;
        var flags = new List<DayFlag>();
        var facts = TradeSequence.Build(trades, limits);

        var revenge = facts.Where(fact => fact.QuickReentryAfterLoss).Select(fact => fact.Trade).ToArray();
        flags.Add(revenge.Length > 0
            ? new DayFlag("revenge", $"{Plural(revenge.Length, "quick re-entry", "quick re-entries")} after a loss",
                $"Entered within {limits.RevengeWindowMinutes} min of a losing exit · {Money(revenge.Sum(trade => trade.NetPnl))} combined", "warn")
            : new DayFlag("revenge", "No quick re-entries after a loss", $"No entry within {limits.RevengeWindowMinutes} min of a losing exit", "ok"));

        if (limits.MaxDailyLoss is { } maxLoss)
        {
            var breach = TradeSequence.FirstCrossing(byExit, running => running <= -maxLoss);
            if (breach.HasValue)
            {
                var after = trades.Where(trade => trade.EntryUtc >= breach.Value).ToArray();
                flags.Add(new DayFlag("loss-limit", "Max daily loss reached",
                    $"Hit −{Money(maxLoss)} at {Local(breach.Value, timeZone):HH:mm}" + (after.Length > 0 ? $" · then {Plural(after.Length, "more trade", "more trades")} for {Money(after.Sum(trade => trade.NetPnl))}" : " · stopped trading"),
                    after.Length > 0 ? "warn" : "info"));
            }
            else
            {
                flags.Add(new DayFlag("loss-limit", "Within max daily loss", $"Realized P&L stayed above −{Money(maxLoss)}", "ok"));
            }
        }

        if (limits.DailyProfitGoal is { } goal)
        {
            var reached = TradeSequence.FirstCrossing(byExit, running => running >= goal);
            if (reached.HasValue)
            {
                var after = trades.Where(trade => trade.EntryUtc >= reached.Value).ToArray();
                flags.Add(new DayFlag("goal", "Daily goal reached",
                    $"Hit {Money(goal)} at {Local(reached.Value, timeZone):HH:mm}" + (after.Length > 0 ? $" · kept trading: {Plural(after.Length, "trade", "trades")} for {Money(after.Sum(trade => trade.NetPnl))}" : " · stopped trading"),
                    after.Length > 0 && after.Sum(trade => trade.NetPnl) < 0m ? "warn" : "ok"));
            }
        }

        if (peakUtc.HasValue)
        {
            var afterPeak = trades.Where(trade => trade.EntryUtc >= peakUtc.Value).ToArray();
            if (afterPeak.Length > 0)
            {
                var result = afterPeak.Sum(trade => trade.NetPnl);
                flags.Add(new DayFlag("after-peak", $"{Plural(afterPeak.Length, "trade", "trades")} after the day's high",
                    $"Peak {Money(peak)} at {Local(peakUtc.Value, timeZone):HH:mm} · trades after it made {Money(result)}", result < 0m ? "warn" : "info"));
            }
        }

        var sizedUp = facts.Where(fact => fact.SizedUpAfterLoss).Select(fact => fact.Trade).ToArray();
        if (sizedUp.Length > 0)
            flags.Add(new DayFlag("size-up", $"{Plural(sizedUp.Length, "trade", "trades")} sized up after a loss",
                $"More contracts than the losing trade before · {Money(sizedUp.Sum(trade => trade.NetPnl))} combined", "warn"));

        var flips = facts.Where(fact => fact.FlippedAfterLoss).Select(fact => fact.Trade).ToArray();
        if (flips.Length > 0)
            flags.Add(new DayFlag("flip", $"{Plural(flips.Length, "direction flip", "direction flips")} after a loss",
                $"Reversed within {limits.RevengeWindowMinutes} min of a losing exit · {Money(flips.Sum(trade => trade.NetPnl))} combined", "warn"));

        AddLosingStreak(flags, trades, byExit, timeZone);

        if (TradeSequence.FindRapidBurst(trades) is { } burst)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((burst.LastEntryUtc - burst.FirstEntryUtc).TotalMinutes));
            flags.Add(new DayFlag("rapid", $"{burst.Trades.Count:N0} trades in {Plural(minutes, "minute", "minutes")}",
                $"Entries {Local(burst.FirstEntryUtc, timeZone):HH:mm}–{Local(burst.LastEntryUtc, timeZone):HH:mm} · {Money(burst.Trades.Sum(trade => trade.NetPnl))} combined", "warn"));
        }

        AddRiskFlags(flags, trades, input.Annotations);
        AddWeakWindow(flags, trades, earlier, timeZone);
        AddProcess(flags, trades, net, input.Annotations);
        AddMistakes(flags, trades, input.Annotations);
        return flags.ToArray();
    }

    /// <summary>The day's longest run of losing exits, when it reaches <see cref="LosingStreakLength"/>.</summary>
    private static void AddLosingStreak(List<DayFlag> flags, Trade[] trades, Trade[] byExit, TimeZoneInfo timeZone)
    {
        int bestStart = 0, bestLength = 0;
        for (var index = 0; index < byExit.Length;)
        {
            if (byExit[index].NetPnl >= 0m)
            {
                index++;
                continue;
            }
            var start = index;
            while (index < byExit.Length && byExit[index].NetPnl < 0m) index++;
            if (index - start > bestLength)
            {
                bestStart = start;
                bestLength = index - start;
            }
        }
        if (bestLength < LosingStreakLength) return;
        var streak = byExit.Skip(bestStart).Take(bestLength).ToArray();
        var lastExit = streak[^1].ExitUtc!.Value;
        var after = trades.Where(trade => trade.EntryUtc >= lastExit).ToArray();
        flags.Add(new DayFlag("streak", $"{bestLength:N0} losers in a row",
            $"{Local(streak.Min(trade => trade.EntryUtc), timeZone):HH:mm}–{Local(lastExit, timeZone):HH:mm} · {Money(streak.Sum(trade => trade.NetPnl))}"
                + (after.Length > 0 ? $" · then {Plural(after.Length, "more trade", "more trades")} for {Money(after.Sum(trade => trade.NetPnl))}" : " · stopped trading"),
            after.Length > 0 ? "warn" : "info"));
    }

    /// <summary>Losses past the planned stop, and winners that first went most of the way to it.</summary>
    private static void AddRiskFlags(List<DayFlag> flags, Trade[] trades, IReadOnlyDictionary<string, TradeReviewAnnotation> annotations)
    {
        var withRisk = trades
            .Select(trade => (Trade: trade, Risk: TradeRisk.Resolve(trade, annotations.GetValueOrDefault(trade.ReviewKey))))
            .Where(item => item.Risk is not null)
            .Select(item => (item.Trade, Risk: item.Risk!))
            .ToArray();

        var beyond = withRisk.Where(item => item.Risk.ResultR(item.Trade) < BeyondStopR).ToArray();
        if (beyond.Length > 0)
        {
            var worst = beyond.Min(item => item.Risk.ResultR(item.Trade));
            var extra = beyond.Sum(item => -item.Trade.GrossPnl - item.Risk.RiskCurrency);
            flags.Add(new DayFlag("beyond-stop", $"{Plural(beyond.Length, "trade", "trades")} lost more than 1R",
                $"Worst {worst.ToString("0.0", CultureInfo.CurrentCulture)}R · {Money(extra)} beyond planned risk", "warn"));
        }

        var threshold = TearSheetMetrics.DefaultRiskDisciplineThresholds.RescueMaeR;
        var rescued = withRisk.Where(item => item.Trade.NetPnl > 0m && item.Risk.MaeR(item.Trade) >= threshold).Select(item => item.Trade).ToArray();
        if (rescued.Length > 0)
            flags.Add(new DayFlag("rescued", Plural(rescued.Length, "rescued winner", "rescued winners"),
                $"Went {threshold.ToString("0.##", CultureInfo.CurrentCulture)}R or more against you before winning · {Money(rescued.Sum(trade => trade.NetPnl))} combined", "warn"));
    }

    /// <summary>Trades entered in half-hours where the trader's earlier trades lose on average.</summary>
    private static void AddWeakWindow(List<DayFlag> flags, Trade[] trades, DailyTradeSummary[] earlier, TimeZoneInfo timeZone)
    {
        var slots = EntrySlots.Build(earlier.SelectMany(day => day.CompletedTrades), timeZone);
        var weak = trades.Where(slots.IsWeak).ToArray();
        if (weak.Length == 0) return;
        var slotIds = weak.Select(slots.SlotOf).Distinct().Order().ToArray();
        var count = slotIds.Sum(slot => slots.Totals(slot).Count);
        var earlierNet = slotIds.Sum(slot => slots.Totals(slot).Net);
        var labels = string.Join(", ", slotIds.Take(3).Select(EntrySlots.Label)) + (slotIds.Length > 3 ? ", …" : string.Empty);
        var today = weak.Sum(trade => trade.NetPnl);
        flags.Add(new DayFlag("weak-window", $"{Plural(weak.Length, "trade", "trades")} in your weak hours",
            $"{labels} · your earlier trades there average {Money(earlierNet / count)} over {count:N0} · today {Money(today)}",
            today < 0m ? "warn" : "info"));
    }

    /// <summary>The trader's own process ratings, plan adherence, grades, and emotions, set against the day's result.</summary>
    private static void AddProcess(List<DayFlag> flags, Trade[] trades, decimal net, IReadOnlyDictionary<string, TradeReviewAnnotation> annotations)
    {
        var reviews = trades.Select(trade => annotations.GetValueOrDefault(trade.ReviewKey)).Where(review => review is not null).Select(review => review!).ToArray();
        var rated = reviews.Where(review => review.ProcessRating.HasValue).ToArray();
        var adherence = reviews.Where(review => !string.IsNullOrWhiteSpace(review.PlanAdherence)).ToArray();
        if (rated.Length == 0 && adherence.Length == 0) return;

        var broken = adherence.Count(review => review.PlanAdherence == "broken");
        var partial = adherence.Count(review => review.PlanAdherence == "partial");
        var average = rated.Length > 0 ? (decimal)rated.Average(review => review.ProcessRating!.Value) : (decimal?)null;
        var poor = broken > 0 || average < 3m;

        var parts = new List<string>();
        if (average.HasValue) parts.Add($"avg process {average.Value.ToString("0.0", CultureInfo.CurrentCulture)}/5 on {rated.Length:N0} of {trades.Length:N0} trades");
        else parts.Add($"plan adherence on {adherence.Length:N0} of {trades.Length:N0} trades");
        var adherenceCounts = new[] { broken > 0 ? $"{broken:N0} broken" : null, partial > 0 ? $"{partial:N0} partial" : null }.Where(part => part is not null).ToArray();
        if (adherenceCounts.Length > 0) parts.Add(string.Join(", ", adherenceCounts));
        if (WeakestGrade(reviews) is { } weakest) parts.Add(weakest);
        var reactive = reviews.Where(review => TradeReviewChoices.IsReactiveState(review.EmotionalState)).ToArray();
        if (reactive.Length > 0)
            parts.Add($"{reactive.Length:N0} taken feeling {string.Join(", ", reactive.Select(review => TradeReviewChoices.EmotionalStateLabel(review.EmotionalState)).Distinct().Take(3))}");

        var (title, lead, tone) = (poor, net < 0m) switch
        {
            (false, false) => ("Good process, green day", string.Empty, "ok"),
            (false, true) => ("Good process, red day", "A normal losing day · ", "ok"),
            (true, false) => ("Poor process, green day", "The result hid the mistakes · ", "warn"),
            _ => ("Poor process, red day", string.Empty, "warn")
        };
        flags.Add(new DayFlag("process", title, lead + string.Join(" · ", parts), tone));
    }

    /// <summary>The area graded worst on average, when its average is below a B.</summary>
    private static string? WeakestGrade(IReadOnlyList<TradeReviewAnnotation> reviews)
    {
        var areas = new (string Name, Func<TradeReviewAnnotation, string> Grade)[]
            {
                ("entries", review => review.EntryGrade),
                ("management", review => review.ManagementGrade),
                ("exits", review => review.ExitGrade)
            }
            .Select(area => (area.Name, Points: reviews.Select(review => TradeReviewChoices.GradePoints(area.Grade(review))).Where(value => value.HasValue).Select(value => (decimal)value!.Value).ToArray()))
            .Where(area => area.Points.Length > 0)
            .Select(area => (area.Name, Average: area.Points.Average()))
            .OrderBy(area => area.Average)
            .ToArray();
        if (areas.Length == 0 || areas[0].Average >= 3m) return null;
        var letter = Math.Round(areas[0].Average, MidpointRounding.AwayFromZero) switch { >= 3m => "B", 2m => "C", _ => "D" };
        return $"{areas[0].Name} graded {letter} on average";
    }

    /// <summary>
    /// Trades the trader marked as mistakes: plan broken or partly followed, a written mistake, or a starter mistake tag.
    /// The starter tags break the total down.
    /// </summary>
    private static void AddMistakes(List<DayFlag> flags, Trade[] trades, IReadOnlyDictionary<string, TradeReviewAnnotation> annotations)
    {
        var mistakes = trades
            .Select(trade => (Trade: trade, Review: annotations.GetValueOrDefault(trade.ReviewKey)))
            .Where(item => item.Review is not null && IsMistake(item.Review))
            .ToArray();
        if (mistakes.Length == 0) return;
        var total = mistakes.Sum(item => item.Trade.NetPnl);
        var byTag = mistakes
            .SelectMany(item => item.Review!.Tags.Where(StarterMistakeTags.IsStarterName).Distinct(StringComparer.OrdinalIgnoreCase).Select(tag => (Tag: tag, item.Trade)))
            .GroupBy(item => item.Tag, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Tag: group.Key, Count: group.Count(), Net: group.Sum(item => item.Trade.NetPnl)))
            .OrderBy(group => group.Net).ThenByDescending(group => group.Count)
            .Take(3)
            .ToArray();
        var detail = byTag.Length > 0
            ? string.Join(" · ", byTag.Select(group => $"{group.Tag} ×{group.Count:N0} ({Money(group.Net)})"))
            : "Plan broken or partial, or a mistake written down · add mistake tags to see which cost most";
        flags.Add(new DayFlag("mistakes", $"Mistakes: {Plural(mistakes.Length, "trade", "trades")}, {Money(total)}", detail, total < 0m ? "warn" : "info"));
    }

    /// <summary>Whether the trader marked this trade as a mistake.</summary>
    internal static bool IsMistake(TradeReviewAnnotation review)
        => review.PlanAdherence is "broken" or "partial"
            || !string.IsNullOrWhiteSpace(review.Mistakes)
            || review.Tags.Any(StarterMistakeTags.IsStarterName);

    private static TradeNumberBucket[] BuildTradeNumbers(IReadOnlyList<DailyTradeSummary> days, Trade[] todayTrades)
    {
        var buckets = new Dictionary<int, List<Trade>>();
        foreach (var day in days)
        {
            var ordered = day.CompletedTrades.OrderBy(trade => trade.EntryUtc).ThenBy(trade => trade.Sequence).ThenBy(trade => trade.Id).ToArray();
            for (var index = 0; index < ordered.Length; index++)
            {
                var number = Math.Min(index + 1, TradeNumberCap);
                if (!buckets.TryGetValue(number, out var list)) buckets[number] = list = new List<Trade>();
                list.Add(ordered[index]);
            }
        }

        var todayByNumber = new Dictionary<int, decimal>();
        for (var index = 0; index < todayTrades.Length; index++)
        {
            var number = Math.Min(index + 1, TradeNumberCap);
            todayByNumber[number] = todayByNumber.GetValueOrDefault(number) + todayTrades[index].NetPnl;
        }

        return buckets.OrderBy(pair => pair.Key).Select(pair => new TradeNumberBucket(
            pair.Key == TradeNumberCap ? $"{TradeNumberCap}+" : pair.Key.ToString(CultureInfo.InvariantCulture),
            pair.Key,
            pair.Value.Count,
            pair.Value.Average(trade => trade.NetPnl),
            100m * pair.Value.Count(trade => trade.NetPnl > 0m) / pair.Value.Count,
            todayByNumber.TryGetValue(pair.Key, out var pnl) ? pnl : null)).ToArray();
    }

    private static GreenDayStats BuildGreenDays(IReadOnlyList<DailyTradeSummary> days, DateOnly date)
    {
        if (days.Count == 0) return new GreenDayStats();
        var nets = days.Select(day => day.RealizedNetPnl).ToArray();
        var green = nets.Where(value => value > 0m).ToArray();
        var red = nets.Where(value => value < 0m).ToArray();
        var averageGreen = green.Length > 0 ? green.Average() : (decimal?)null;
        var averageRed = red.Length > 0 ? -red.Average() : (decimal?)null;
        var worstRed = red.Length > 0 ? red.Min() : (decimal?)null;

        var rolling = new List<GreenDayRollingPoint>();
        for (var end = 0; end < days.Count; end++)
        {
            var start = Math.Max(0, end - GreenDayWindow + 1);
            var count = end - start + 1;
            if (count < MinimumComparisonDays) continue;
            var greens = 0;
            for (var index = start; index <= end; index++) if (nets[index] > 0m) greens++;
            rolling.Add(new GreenDayRollingPoint(days[end].Date, count, 100m * greens / count));
        }

        var streak = 0;
        var position = -1;
        for (var index = 0; index < days.Count; index++) if (days[index].Date <= date) position = index;
        if (position >= 0 && nets[position] != 0m)
        {
            var sign = Math.Sign(nets[position]);
            for (var index = position; index >= 0 && Math.Sign(nets[index]) == sign; index--) streak += sign;
        }

        return new GreenDayStats
        {
            DayCount = days.Count,
            GreenDays = green.Length,
            RedDays = red.Length,
            GreenRate = 100m * green.Length / days.Count,
            AverageGreen = averageGreen,
            AverageRed = averageRed,
            PayoffRatio = averageGreen.HasValue && averageRed is > 0m ? averageGreen / averageRed : null,
            WorstRed = worstRed,
            WorstRedInGreenDays = worstRed.HasValue && averageGreen is > 0m ? -worstRed / averageGreen : null,
            StreakAtDate = streak,
            Rolling = rolling
        };
    }

    private static SessionCurve BuildSession(IReadOnlyList<DailyTradeSummary> days, DateOnly date, TimeZoneInfo timeZone)
    {
        if (days.Count == 0) return new SessionCurve { SlotMinutes = SessionSlotMinutes };

        // Completed trades belong to their local exit date, so exit minutes always fall within that day.
        var exits = days.ToDictionary(
            day => day.Date,
            day => day.CompletedTrades.Select(trade => (Minute: Local(trade.ExitUtc!.Value, timeZone).TimeOfDay.TotalMinutes, trade.NetPnl)).ToArray());
        var all = exits.Values.SelectMany(values => values).ToArray();
        var first = (int)Math.Floor(all.Min(value => value.Minute) / SessionSlotMinutes) * SessionSlotMinutes;
        var start = Math.Max(0, first - SessionSlotMinutes);
        var end = Math.Min(24 * 60, (int)Math.Ceiling(all.Max(value => value.Minute) / SessionSlotMinutes) * SessionSlotMinutes + SessionSlotMinutes);
        var slots = Enumerable.Range(0, (end - start) / SessionSlotMinutes + 1).Select(step => start + step * SessionSlotMinutes).ToArray();

        decimal Value((double Minute, decimal NetPnl)[] values, int slot) => values.Where(value => value.Minute < slot).Sum(value => value.NetPnl);

        var average = slots.Select(slot => exits.Values.Sum(values => Value(values, slot)) / exits.Count).ToArray();
        var today = exits.TryGetValue(date, out var todayExits)
            ? slots.Select(slot => (decimal?)Value(todayExits, slot)).ToArray()
            : Array.Empty<decimal?>();
        return new SessionCurve
        {
            SlotMinutes = SessionSlotMinutes,
            Labels = slots.Select(slot => slot >= 24 * 60 ? "24:00" : TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(slot)).ToString("HH:mm", CultureInfo.InvariantCulture)).ToArray(),
            Average = average,
            Today = today,
            DayCount = exits.Count
        };
    }

    private static readonly MaeTargetSettings NoMaeTargets = new();

    private static DayTradeHeat[] BuildTradeHeat(Trade[] trades, TimeZoneInfo timeZone)
        => trades.Select((trade, index) => new DayTradeHeat(
                index + 1,
                $"{trade.Symbol} {trade.Direction}".Trim(),
                Local(trade.EntryUtc, timeZone),
                Local(trade.ExitUtc!.Value, timeZone),
                trade.NetPnl,
                MaeReviewMetrics.Build(trade, NoMaeTargets).PositionMae))
            .ToArray();

    /// <summary>The share of the sample below the value, counting ties as half, as 0–100.</summary>
    internal static decimal Percentile(decimal value, IEnumerable<decimal> sample)
    {
        var values = sample.ToArray();
        if (values.Length == 0) return 50m;
        var below = values.Count(other => other < value);
        var equal = values.Count(other => other == value);
        var share = 100m * (below + equal / 2m) / values.Length;
        var rounded = Math.Round(share, 0);
        // Rounding never claims none or all of the sample for a value that is not past every other one.
        if (rounded == 0m && share > 0m) return 1m;
        if (rounded == 100m && share < 100m) return 99m;
        return rounded;
    }

    internal static decimal Median(IEnumerable<decimal> source)
    {
        var values = source.OrderBy(value => value).ToArray();
        if (values.Length == 0) return 0m;
        var middle = values.Length / 2;
        return values.Length % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2m;
    }

    internal static string Ordinal(decimal value)
    {
        var number = (int)Math.Round(value);
        var suffix = (number % 100) is 11 or 12 or 13 ? "th" : (number % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
        return number.ToString(CultureInfo.InvariantCulture) + suffix;
    }

    /// <summary>−1 when the value is below every value in the sample, 1 when above every one, otherwise 0.</summary>
    internal static int Extreme(decimal value, IReadOnlyCollection<decimal> sample)
        => sample.Count == 0 ? 0 : sample.All(other => value < other) ? -1 : sample.All(other => value > other) ? 1 : 0;

    internal static string Times(decimal ratio) => $"{ratio.ToString("0.0", CultureInfo.InvariantCulture)}×";

    internal static string Duration(TimeSpan value) => value.TotalHours >= 1
        ? $"{(int)value.TotalHours}h {value.Minutes:00}m"
        : value.TotalMinutes >= 1 ? $"{value.Minutes}m {value.Seconds:00}s" : $"{Math.Max(0, value.Seconds)}s";

    internal static string Plural(int count, string singular, string plural) => $"{count:N0} {(count == 1 ? singular : plural)}";

    internal static string Money(decimal value) => value.ToString("C2", CultureInfo.CurrentCulture);

    internal static DateTime Local(DateTimeOffset utc, TimeZoneInfo timeZone) => TimeZoneInfo.ConvertTime(utc, timeZone).DateTime;
}
