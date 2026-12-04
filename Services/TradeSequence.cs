using System.Globalization;
using TradeFoundry.Core;

namespace TradeFoundry.Services;

/// <summary>Where one completed trade sits in its day: what came before it and which daily lines it crossed.</summary>
public sealed record TradeSequenceFacts
{
    public required Trade Trade { get; init; }
    /// <summary>1-based position in entry order.</summary>
    public int Number { get; init; }
    /// <summary>The most recent trade to exit at or before this entry.</summary>
    public Trade? Previous { get; init; }
    public TimeSpan? SincePreviousExit { get; init; }
    /// <summary>Realized net P&amp;L of the trades that exited at or before this entry.</summary>
    public decimal DayPnlAtEntry { get; init; }
    /// <summary>Entered within the revenge window of a losing exit.</summary>
    public bool QuickReentryAfterLoss { get; init; }
    /// <summary>Larger than the losing trade just before it.</summary>
    public bool SizedUpAfterLoss { get; init; }
    /// <summary>Opposite direction to a losing trade that exited within the revenge window.</summary>
    public bool FlippedAfterLoss { get; init; }
    public bool AfterLossLimit { get; init; }
    public bool AfterGoal { get; init; }
    /// <summary>Consecutive losing exits immediately before this entry.</summary>
    public int LossesInARowBefore { get; init; }
    /// <summary>Part of the day's busiest burst of entries, when that burst counts as rapid fire.</summary>
    public bool InRapidBurst { get; init; }
}

/// <summary>The day's busiest burst of entries.</summary>
public sealed record RapidBurst(IReadOnlyList<Trade> Trades, DateTimeOffset FirstEntryUtc, DateTimeOffset LastEntryUtc);

/// <summary>Works out each completed trade's place in its day. The day flags and the trade report card share it.</summary>
public static class TradeSequence
{
    /// <summary>Entries this close together count toward a burst.</summary>
    public static readonly TimeSpan RapidWindow = TimeSpan.FromMinutes(15);
    /// <summary>A burst needs at least this many entries inside <see cref="RapidWindow"/>.</summary>
    public const int RapidTradeCount = 5;

    public static Trade[] EntryOrder(IEnumerable<Trade> trades) => trades
        .Where(trade => trade.ExitUtc.HasValue)
        .OrderBy(trade => trade.EntryUtc).ThenBy(trade => trade.Sequence).ThenBy(trade => trade.Id)
        .ToArray();

    public static Trade[] ExitOrder(IEnumerable<Trade> trades) => trades
        .Where(trade => trade.ExitUtc.HasValue)
        .OrderBy(trade => trade.ExitUtc).ThenBy(trade => trade.Sequence).ThenBy(trade => trade.Id)
        .ToArray();

    public static TradeSequenceFacts[] Build(IEnumerable<Trade> dayTrades, DailyLimitSettings limits)
    {
        var trades = EntryOrder(dayTrades);
        var byExit = ExitOrder(trades);
        var window = RevengeWindow(limits);
        var lossLimitAt = limits.MaxDailyLoss is { } maxLoss ? FirstCrossing(byExit, running => running <= -maxLoss) : null;
        var goalAt = limits.DailyProfitGoal is { } goal ? FirstCrossing(byExit, running => running >= goal) : null;
        var burst = FindRapidBurst(trades);
        // Trade has reference equality, so the set matches these exact instances.
        var inBurst = burst is null ? new HashSet<Trade>() : burst.Trades.ToHashSet();

        return trades.Select((trade, index) =>
        {
            var closedBefore = byExit.Where(other => !ReferenceEquals(other, trade) && other.ExitUtc <= trade.EntryUtc).ToArray();
            var previous = closedBefore.Length > 0 ? closedBefore[^1] : null;
            var since = previous is null ? (TimeSpan?)null : trade.EntryUtc - previous.ExitUtc!.Value;
            var quickAfterLoss = previous is { NetPnl: < 0m } && since <= window;
            var lossesInARow = 0;
            for (var position = closedBefore.Length - 1; position >= 0 && closedBefore[position].NetPnl < 0m; position--) lossesInARow++;
            return new TradeSequenceFacts
            {
                Trade = trade,
                Number = index + 1,
                Previous = previous,
                SincePreviousExit = since,
                DayPnlAtEntry = closedBefore.Sum(other => other.NetPnl),
                QuickReentryAfterLoss = quickAfterLoss,
                SizedUpAfterLoss = previous is { NetPnl: < 0m } && Contracts(trade) > Contracts(previous),
                FlippedAfterLoss = quickAfterLoss && IsOpposite(trade.Direction, previous!.Direction),
                AfterLossLimit = lossLimitAt.HasValue && trade.EntryUtc >= lossLimitAt.Value,
                AfterGoal = goalAt.HasValue && trade.EntryUtc >= goalAt.Value,
                LossesInARowBefore = lossesInARow,
                InRapidBurst = inBurst.Contains(trade)
            };
        }).ToArray();
    }

    public static TimeSpan RevengeWindow(DailyLimitSettings limits) => TimeSpan.FromMinutes(Math.Max(1, limits.RevengeWindowMinutes));

    /// <summary>The first exit at which the day's running realized P&amp;L met <paramref name="crossed"/>.</summary>
    public static DateTimeOffset? FirstCrossing(IEnumerable<Trade> byExit, Func<decimal, bool> crossed)
    {
        var running = 0m;
        foreach (var trade in byExit)
        {
            running += trade.NetPnl;
            if (crossed(running)) return trade.ExitUtc;
        }
        return null;
    }

    /// <summary>The largest group of entries inside <see cref="RapidWindow"/>, or null when it is smaller than <see cref="RapidTradeCount"/>.</summary>
    public static RapidBurst? FindRapidBurst(IReadOnlyList<Trade> entryOrdered)
    {
        int bestStart = 0, bestEnd = -1, start = 0;
        for (var end = 0; end < entryOrdered.Count; end++)
        {
            while (entryOrdered[end].EntryUtc - entryOrdered[start].EntryUtc > RapidWindow) start++;
            if (end - start > bestEnd - bestStart)
            {
                bestStart = start;
                bestEnd = end;
            }
        }
        var count = bestEnd - bestStart + 1;
        if (count < RapidTradeCount) return null;
        var trades = entryOrdered.Skip(bestStart).Take(count).ToArray();
        return new RapidBurst(trades, trades[0].EntryUtc, trades[^1].EntryUtc);
    }

    /// <summary>The trade's position size in contracts, never below one.</summary>
    public static int Contracts(Trade trade) => Math.Max(1, trade.Quantity > 0 ? trade.Quantity : trade.ClosedQuantity);

    private static bool IsOpposite(string direction, string other)
        => !string.IsNullOrWhiteSpace(direction) && !string.IsNullOrWhiteSpace(other) && !direction.Trim().Equals(other.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>A trade's planned risk, from the review's plan when one is set, otherwise from the imported stop.</summary>
/// <param name="RiskPoints">Planned risk per contract, in points.</param>
/// <param name="RiskCurrency">Planned risk for the whole position.</param>
/// <param name="TargetPoints">Distance from entry to the planned target per contract, when a target is known.</param>
public sealed record TradeRisk(decimal RiskPoints, decimal RiskCurrency, decimal? TargetPoints)
{
    public decimal? TargetR => TargetPoints is { } target && RiskPoints > 0m ? target / RiskPoints : null;

    /// <summary>
    /// Resolves risk in the same order as the MAE review: the review's planned risk currency, its planned risk points,
    /// its planned stop, then the imported stop. Null when none of them gives a positive risk.
    /// </summary>
    public static TradeRisk? Resolve(Trade trade, TradeReviewAnnotation? annotation)
    {
        var contracts = TradeSequence.Contracts(trade);
        var pointValue = PointValue(trade);
        if (pointValue <= 0m) return null;
        var plannedEntry = annotation?.PlannedEntryPrice ?? trade.EntryPrice;

        decimal? riskPoints = null;
        if (annotation?.PlannedRiskCurrency is > 0m) riskPoints = annotation.PlannedRiskCurrency.Value / (contracts * pointValue);
        else if (annotation?.PlannedRiskPoints is > 0m) riskPoints = annotation.PlannedRiskPoints.Value;
        else if (annotation?.PlannedStopPrice is { } plannedStop && plannedStop != plannedEntry) riskPoints = Math.Abs(plannedEntry - plannedStop);
        else if (trade.InitialRiskPoints is > 0m) riskPoints = trade.InitialRiskPoints.Value;
        else if (trade.InitialRiskCurrency is > 0m) riskPoints = trade.InitialRiskCurrency.Value / (contracts * pointValue);
        if (riskPoints is not > 0m) return null;

        decimal? targetPoints = null;
        if (annotation?.PlannedTargetPrice is { } plannedTarget) targetPoints = Math.Abs(plannedTarget - plannedEntry);
        else if (trade.InitialTargetPrice is { } target) targetPoints = Math.Abs(target - trade.EntryPrice);
        if (targetPoints == 0m) targetPoints = null;

        return new TradeRisk(riskPoints.Value, riskPoints.Value * contracts * pointValue, targetPoints);
    }

    /// <summary>The trade's gross result in R.</summary>
    public decimal ResultR(Trade trade) => trade.GrossPnl / RiskCurrency;

    public decimal? MaeR(Trade trade) => trade.MaePoints is { } mae ? Math.Abs(mae) / RiskPoints : null;

    public decimal? MfeR(Trade trade) => trade.MfePoints is { } mfe ? Math.Max(0m, mfe) / RiskPoints : null;

    public static decimal PointValue(Trade trade)
    {
        if (trade.PointValue > 0m) return trade.PointValue;
        var instrument = string.IsNullOrWhiteSpace(trade.Instrument) ? trade.Symbol : trade.Instrument;
        return InstrumentCatalog.Resolve(InstrumentCatalog.ExtractRoot(instrument)).PointValue;
    }

    /// <summary>The trade's gross result per contract, in points.</summary>
    public static decimal ResultPoints(Trade trade)
    {
        var pointValue = PointValue(trade);
        return pointValue > 0m ? trade.GrossPnl / (TradeSequence.Contracts(trade) * pointValue) : trade.AveragePoints;
    }
}

/// <summary>Average results by half-hour of entry, used to spot the times of day a trader tends to lose.</summary>
public sealed class EntrySlots
{
    public const int SlotMinutes = 30;
    /// <summary>A slot needs this many earlier trades before its average counts.</summary>
    public const int MinimumTrades = 20;

    private readonly Dictionary<int, (int Count, decimal Net)> _slots;
    private readonly TimeZoneInfo _timeZone;

    private EntrySlots(Dictionary<int, (int Count, decimal Net)> slots, TimeZoneInfo timeZone)
    {
        _slots = slots;
        _timeZone = timeZone;
    }

    public static EntrySlots Build(IEnumerable<Trade> trades, TimeZoneInfo timeZone)
    {
        var slots = new Dictionary<int, (int Count, decimal Net)>();
        foreach (var trade in trades)
        {
            var slot = SlotOf(trade.EntryUtc, timeZone);
            var current = slots.GetValueOrDefault(slot);
            slots[slot] = (current.Count + 1, current.Net + trade.NetPnl);
        }
        return new EntrySlots(slots, timeZone);
    }

    public int SlotOf(Trade trade) => SlotOf(trade.EntryUtc, _timeZone);

    /// <summary>Whether earlier trades entered in this trade's half-hour lose on average, with enough of them to say so.</summary>
    public bool IsWeak(Trade trade) => IsWeak(SlotOf(trade));

    public bool IsWeak(int slot) => _slots.TryGetValue(slot, out var value) && value.Count >= MinimumTrades && value.Net < 0m;

    public (int Count, decimal Net) Totals(int slot) => _slots.GetValueOrDefault(slot);

    public static string Label(int slot)
    {
        static string Clock(int minutes) => minutes >= 24 * 60 ? "24:00" : TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(minutes)).ToString("HH:mm", CultureInfo.InvariantCulture);
        return $"{Clock(slot)}–{Clock(slot + SlotMinutes)}";
    }

    private static int SlotOf(DateTimeOffset utc, TimeZoneInfo timeZone)
        => (int)(TimeZoneInfo.ConvertTime(utc, timeZone).TimeOfDay.TotalMinutes / SlotMinutes) * SlotMinutes;
}
