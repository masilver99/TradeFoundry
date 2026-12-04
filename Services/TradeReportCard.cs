using System.Globalization;
using TradeFoundry.Core;

namespace TradeFoundry.Services;

/// <param name="Tone">good, bad, warn, or neutral.</param>
public sealed record ReportCardItem(string Key, string Label, string Value, string Detail, string Tone);

/// <param name="Tone">warn or info.</param>
/// <param name="Explanation">What the label means, for the tooltip.</param>
public sealed record ReportCardFlag(string Key, string Label, string Tone, string Explanation);

/// <summary>What the imported facts say about one completed trade: how it was entered, managed, and exited, and how it compares.</summary>
public sealed class TradeReportCard
{
    public static readonly TradeReportCard Empty = new();
    public IReadOnlyList<ReportCardItem> Items { get; init; } = Array.Empty<ReportCardItem>();
    public IReadOnlyList<ReportCardFlag> Flags { get; init; } = Array.Empty<ReportCardFlag>();
    public bool IsEmpty => Items.Count == 0 && Flags.Count == 0;
}

/// <summary>Everything the report cards for one day are built from.</summary>
public sealed class TradeReportCardSources
{
    public DateOnly Date { get; init; }
    /// <summary>The day's completed trades.</summary>
    public IReadOnlyList<Trade> DayTrades { get; init; } = Array.Empty<Trade>();
    /// <summary>Completed trades in the journal filter, on any day; comparisons use the ones entered before each trade.</summary>
    public IReadOnlyList<Trade> History { get; init; } = Array.Empty<Trade>();
    /// <summary>Review annotations by review key: planned risk for each trade and the free-text setup label for grouping.</summary>
    public IReadOnlyDictionary<string, TradeReviewAnnotation> Annotations { get; init; } = new Dictionary<string, TradeReviewAnnotation>();
    /// <summary>The primary attached setup's name by trade id.</summary>
    public IReadOnlyDictionary<Guid, string> SetupNames { get; init; } = new Dictionary<Guid, string>();
    public DailyLimitSettings Limits { get; init; } = new();
    public string TimeZoneId { get; init; } = "UTC";
    /// <summary>Bars after the day's exits by symbol, used to show what price did once each trade was closed.</summary>
    public IReadOnlyDictionary<string, ExitBars> BarsAfterExits { get; init; } = new Dictionary<string, ExitBars>(StringComparer.OrdinalIgnoreCase);
}

/// <param name="Interval">The bars' interval, such as 1m, shown in the detail.</param>
public sealed record ExitBars(IReadOnlyList<Bar> Bars, string Interval);

/// <summary>Builds the report card for each completed trade of one day.</summary>
public static class TradeReportCards
{
    /// <summary>Comparisons with similar trades or typical hold times need this many earlier trades.</summary>
    public const int MinimumComparisonTrades = 10;
    public static readonly TimeSpan AfterExitWindow = TimeSpan.FromMinutes(30);
    /// <summary>An entry chase is never shorter than this many ticks.</summary>
    public const int ChaseTicks = 2;
    /// <summary>An entry that filled this share of the planned risk worse than the order's first price chased.</summary>
    public const decimal ChaseR = .25m;
    /// <summary>Without a planned risk, an entry this many ticks worse than the order's first price chased.</summary>
    public const int ChaseTicksWithoutRisk = 8;
    /// <summary>A stop exit this many ticks or more worse than where the stop was first placed was moved away, or slipped badly.</summary>
    public const int StopMovedAwayTicks = 4;
    /// <summary>A losing trade that first showed this much open profit, in R, went green to red.</summary>
    public const decimal GreenToRedR = .5m;

    public static IReadOnlyDictionary<string, TradeReportCard> Build(TradeReportCardSources sources)
    {
        var timeZone = TimeZoneCatalog.Resolve(sources.TimeZoneId);
        var facts = TradeSequence.Build(sources.DayTrades, sources.Limits);
        var history = sources.History.Where(trade => trade.ExitUtc.HasValue && trade.Status.Equals("closed", StringComparison.OrdinalIgnoreCase)).ToArray();
        var earlierDays = history.Where(trade => LocalDate(trade, timeZone) < sources.Date);
        var slots = EntrySlots.Build(earlierDays, timeZone);
        var cards = new Dictionary<string, TradeReportCard>(StringComparer.Ordinal);
        foreach (var fact in facts)
        {
            if (string.IsNullOrEmpty(fact.Trade.ReviewKey)) continue;
            cards[fact.Trade.ReviewKey] = BuildOne(fact, facts.Length, history, slots, sources, timeZone);
        }
        return cards;
    }

    private static TradeReportCard BuildOne(TradeSequenceFacts fact, int dayCount, Trade[] history, EntrySlots slots, TradeReportCardSources sources, TimeZoneInfo timeZone)
    {
        var trade = fact.Trade;
        var annotation = sources.Annotations.GetValueOrDefault(trade.ReviewKey);
        var risk = TradeRisk.Resolve(trade, annotation);
        var earlier = history.Where(other => other.EntryUtc < trade.EntryUtc && other.Id != trade.Id).ToArray();
        var items = new List<ReportCardItem>();

        items.Add(Context(fact, dayCount, timeZone));
        if (risk is not null) items.Add(RPath(trade, risk));
        if (ExitEfficiency(trade, risk) is { } exit) items.Add(exit);
        if (EntryTiming(trade) is { } entry) items.Add(entry);
        if (Fills(trade, risk) is { } fills) items.Add(fills);
        if (Similar(trade, annotation, earlier, sources) is { } similar) items.Add(similar);
        if (HoldTime(trade, earlier) is { } hold) items.Add(hold);
        if (AfterExit(trade, sources) is { } after) items.Add(after);
        if (Fees(trade) is { } fees) items.Add(fees);

        return new TradeReportCard { Items = items, Flags = Flags(fact, risk, annotation, slots) };
    }

    private static ReportCardItem Context(TradeSequenceFacts fact, int dayCount, TimeZoneInfo timeZone)
    {
        var parts = new List<string>();
        if (fact.Previous is { } previous && fact.SincePreviousExit is { } since)
        {
            var outcome = previous.NetPnl > 0m ? "win" : previous.NetPnl < 0m ? "loss" : "scratch";
            parts.Add($"{Gap(since)} after a {DayStatistics.Money(previous.NetPnl)} {outcome}");
        }
        else
        {
            parts.Add(fact.Number == 1 ? "first trade of the day" : "entered while another trade was open");
        }
        if (fact.Number > 1) parts.Add($"day at {DayStatistics.Money(fact.DayPnlAtEntry)}");
        if (fact.AfterLossLimit) parts.Add("after the max daily loss");
        if (fact.AfterGoal) parts.Add("after the daily goal");
        var tone = fact.AfterLossLimit || fact.QuickReentryAfterLoss || fact.SizedUpAfterLoss || fact.FlippedAfterLoss ? "warn" : "neutral";
        return new ReportCardItem("context", "Context", $"Trade {fact.Number:N0} of {dayCount:N0}", string.Join(" · ", parts), tone);
    }

    private static ReportCardItem RPath(Trade trade, TradeRisk risk)
    {
        var result = risk.ResultR(trade);
        var steps = new List<string>();
        if (risk.MaeR(trade) is { } mae) steps.Add($"worst {R(-mae)}");
        if (risk.MfeR(trade) is { } mfe) steps.Add($"best {R(mfe)}");
        steps.Add($"exit {R(result)}");
        var detail = string.Join(" → ", steps);
        if (risk.TargetR is { } target)
            detail += $" · target {target.ToString("0.0", CultureInfo.CurrentCulture)}R" + (risk.MfeR(trade) >= target ? " (reached)" : string.Empty);
        detail += $" · risk {Points(risk.RiskPoints)} pts";
        var tone = result >= 1m ? "good" : result < DayStatistics.BeyondStopR ? "bad" : "neutral";
        return new ReportCardItem("r-path", "R path", R(result), detail, tone);
    }

    /// <summary>How much of the best open profit the exit kept, or for a loser, how much open profit it had first.</summary>
    private static ReportCardItem? ExitEfficiency(Trade trade, TradeRisk? risk)
    {
        if (trade.MfePoints is not { } rawMfe) return null;
        var mfe = Math.Max(0m, rawMfe);
        if (mfe <= 0m) return null;
        var result = TradeRisk.ResultPoints(trade);
        if (result > 0m)
        {
            var capture = Math.Min(1m, result / mfe);
            return new ReportCardItem("exit-efficiency", "Exit efficiency", $"{capture:0%} of the move",
                $"best +{Points(mfe)} pts · exited +{Points(result)} pts", capture >= .6m ? "good" : capture < .35m ? "warn" : "neutral");
        }

        var mfeR = risk?.MfeR(trade);
        if (mfeR is { } r)
        {
            if (r < GreenToRedR) return null;
            return new ReportCardItem("green-to-red", "Green to red", $"Was {R(r)}",
                $"+{Points(mfe)} pts in your favor before closing at {R(risk!.ResultR(trade))}", r >= 1m ? "bad" : "warn");
        }

        var ticks = trade.TickSize > 0m ? mfe / trade.TickSize : (decimal?)null;
        if (ticks is not >= 4m) return null;
        return new ReportCardItem("green-to-red", "Green to red", $"Was +{Points(mfe)} pts",
            $"before closing at {Points(result)} pts", "warn");
    }

    /// <summary>How much of the trade's range was in its favor: best open profit over best plus worst.</summary>
    private static ReportCardItem? EntryTiming(Trade trade)
    {
        if (trade.MaePoints is not { } rawMae || trade.MfePoints is not { } rawMfe) return null;
        var mae = Math.Abs(rawMae);
        var mfe = Math.Max(0m, rawMfe);
        if (mae + mfe <= 0m) return null;
        var score = mfe / (mae + mfe);
        return new ReportCardItem("entry-timing", "Entry timing", $"{score:0%} in your favor",
            $"{Points(mae)} pts against you · {Points(mfe)} pts for you", score >= .7m ? "good" : score < .4m ? "warn" : "neutral");
    }

    /// <summary>
    /// Fills against the price each order was first placed at. Moving an order before it fills counts too, so this
    /// shows a chased entry or a moved stop or target as well as plain slippage.
    /// </summary>
    private static ReportCardItem? Fills(Trade trade, TradeRisk? risk)
    {
        if (trade.EntryChasePoints is null && trade.ExitChasePoints is null) return null;
        var parts = new List<string>();
        string? value = null;
        var tone = "neutral";
        if (trade.EntryChasePoints is { } entry)
        {
            value = entry > 0m ? $"Entry {Ticks(trade, entry, signed: false)} worse" : entry < 0m ? $"Entry {Ticks(trade, -entry, signed: false)} better" : "Entry at order price";
            tone = Chased(trade, risk) ? "warn" : entry <= 0m ? "good" : "neutral";
            if (trade.EntryOrderPrice is { } price) parts.Add($"entry order first at {Points(price)}");
        }
        if (trade.ExitChasePoints is { } exit)
        {
            var described = ExitFill(trade, exit);
            parts.Add(described);
            if (value is null)
            {
                value = char.ToUpper(described[0], CultureInfo.CurrentCulture) + described[1..];
                tone = StopMovedAway(trade) ? "warn" : "neutral";
            }
            else if (StopMovedAway(trade))
            {
                tone = "warn";
            }
        }
        parts.Add("vs where each order was first placed");
        return new ReportCardItem("fills", "Order fills", value!, string.Join(" · ", parts), tone);
    }

    /// <summary>Positive exit chase means the exit filled worse than the exit order's first price.</summary>
    private static string ExitFill(Trade trade, decimal chase)
    {
        var ticks = Ticks(trade, Math.Abs(chase), signed: false);
        if (trade.ExitType.Equals("stop", StringComparison.OrdinalIgnoreCase))
            return chase < 0m ? $"stop moved {ticks} your way" : chase > 0m ? $"stop filled {ticks} past its first price" : "stop filled at its first price";
        if (trade.ExitType.Equals("target", StringComparison.OrdinalIgnoreCase))
            return chase > 0m ? $"target pulled in {ticks}" : chase < 0m ? $"target moved out {ticks}" : "target filled at its first price";
        return chase > 0m ? $"exit {ticks} worse than its order" : chase < 0m ? $"exit {ticks} better than its order" : "exit at its order price";
    }

    /// <summary>
    /// The entry filled a quarter of the planned risk or more (and at least two ticks) worse than the entry order was
    /// first placed; without a planned risk, eight ticks or more.
    /// </summary>
    internal static bool Chased(Trade trade, TradeRisk? risk)
    {
        if (trade.EntryChasePoints is not { } chase || chase <= 0m) return false;
        var tick = Math.Max(0m, trade.TickSize);
        if (risk is not null) return chase >= Math.Max(ChaseTicks * tick, ChaseR * risk.RiskPoints);
        return tick > 0m && chase >= ChaseTicksWithoutRisk * tick;
    }

    internal static bool StopMovedAway(Trade trade)
        => trade.ExitType.Equals("stop", StringComparison.OrdinalIgnoreCase)
            && trade.ExitChasePoints is { } chase
            && trade.TickSize > 0m
            && chase >= StopMovedAwayTicks * trade.TickSize;

    /// <summary>Where the result ranks among earlier trades of the same setup, setup label, or instrument and direction.</summary>
    private static ReportCardItem? Similar(Trade trade, TradeReviewAnnotation? annotation, Trade[] earlier, TradeReportCardSources sources)
    {
        Func<Trade, bool> matches;
        string group;
        if (sources.SetupNames.TryGetValue(trade.Id, out var setup))
        {
            matches = other => sources.SetupNames.TryGetValue(other.Id, out var name) && name.Equals(setup, StringComparison.OrdinalIgnoreCase);
            group = $"{setup} trades";
        }
        else if (!string.IsNullOrWhiteSpace(annotation?.Setup))
        {
            var label = annotation.Setup.Trim();
            matches = other => sources.Annotations.TryGetValue(other.ReviewKey, out var review) && review.Setup.Trim().Equals(label, StringComparison.OrdinalIgnoreCase);
            group = $"“{label}” trades";
        }
        else
        {
            var instrument = Instrument(trade);
            matches = other => Instrument(other).Equals(instrument, StringComparison.OrdinalIgnoreCase) && other.Direction.Equals(trade.Direction, StringComparison.OrdinalIgnoreCase);
            group = $"{instrument} {trade.Direction.ToLowerInvariant()} trades".Trim();
        }

        var peers = earlier.Where(matches).Select(other => other.NetPnl).ToArray();
        if (peers.Length < MinimumComparisonTrades) return null;
        var percentile = DayStatistics.Percentile(trade.NetPnl, peers);
        var detail = $"of your {peers.Length:N0} earlier {group} · they average {DayStatistics.Money(peers.Average())}";
        return DayStatistics.Extreme(trade.NetPnl, peers) switch
        {
            < 0 => new ReportCardItem("similar", "Vs similar trades", "Worst yet", detail, "bad"),
            > 0 => new ReportCardItem("similar", "Vs similar trades", "Best yet", detail, "good"),
            _ when percentile >= 80 => new ReportCardItem("similar", "Vs similar trades", $"Top {Math.Max(1, 100 - percentile):0}%", detail, "good"),
            _ when percentile <= 20 => new ReportCardItem("similar", "Vs similar trades", $"Bottom {Math.Max(1, percentile):0}%", detail, "bad"),
            _ => new ReportCardItem("similar", "Vs similar trades", $"{DayStatistics.Ordinal(percentile)} percentile", detail, "neutral")
        };
    }

    /// <summary>Hold time against the median of earlier trades with the same outcome.</summary>
    private static ReportCardItem? HoldTime(Trade trade, Trade[] earlier)
    {
        if (trade.NetPnl == 0m || trade.Duration is not { } hold) return null;
        var winner = trade.NetPnl > 0m;
        var peers = earlier.Where(other => winner ? other.NetPnl > 0m : other.NetPnl < 0m)
            .Select(other => (decimal)Math.Max(0, other.Duration!.Value.TotalSeconds))
            .ToArray();
        if (peers.Length < MinimumComparisonTrades) return null;
        var median = DayStatistics.Median(peers);
        if (median <= 0m) return null;
        var ratio = (decimal)hold.TotalSeconds / median;
        var noun = winner ? "winner" : "loser";
        var tone = !winner && ratio >= 2m ? "warn" : winner && ratio <= .5m ? "warn" : "neutral";
        return new ReportCardItem("hold", "Hold time", $"{DayStatistics.Times(ratio)} your median {noun}",
            $"held {DayStatistics.Duration(hold)} · median {noun} {DayStatistics.Duration(TimeSpan.FromSeconds((double)median))}", tone);
    }

    /// <summary>How far price went for and against the closed position in the half hour after the exit.</summary>
    private static ReportCardItem? AfterExit(Trade trade, TradeReportCardSources sources)
    {
        if (trade.ExitUtc is not { } exitUtc || trade.ExitPrice is not { } exitPrice) return null;
        if (!sources.BarsAfterExits.TryGetValue(trade.Symbol, out var exitBars)) return null;
        var window = exitBars.Bars.Where(bar => bar.EventUtc >= exitUtc && bar.EventUtc < exitUtc + AfterExitWindow).ToArray();
        if (window.Length == 0) return null;
        var isLong = !trade.Direction.Equals("Short", StringComparison.OrdinalIgnoreCase);
        var favorable = Math.Max(0m, isLong ? window.Max(bar => bar.High) - exitPrice : exitPrice - window.Min(bar => bar.Low));
        var adverse = Math.Max(0m, isLong ? exitPrice - window.Min(bar => bar.Low) : window.Max(bar => bar.High) - exitPrice);
        var dollars = TradeRisk.PointValue(trade) * TradeSequence.Contracts(trade);
        var minutes = (int)AfterExitWindow.TotalMinutes;
        var interval = string.IsNullOrWhiteSpace(exitBars.Interval) ? string.Empty : $" ({exitBars.Interval} bars)";
        var detail = $"next {minutes} min{interval}: up to {Points(favorable)} pts your way ({DayStatistics.Money(favorable * dollars)}), {Points(adverse)} pts against";
        var tick = trade.TickSize > 0m ? trade.TickSize : 0m;
        if (adverse > favorable)
            return new ReportCardItem("after-exit", "After the exit", $"Exit saved {Points(adverse)} pts", detail, "good");
        var leftMoney = favorable > 0m && favorable >= 2m * Math.Max(adverse, tick);
        return new ReportCardItem("after-exit", "After the exit", favorable > 0m ? $"Ran {Points(favorable)} pts more" : "Flat after exit", detail, leftMoney ? "warn" : "neutral");
    }

    /// <summary>Fees as a share of gross, shown once they take a tenth or more.</summary>
    private static ReportCardItem? Fees(Trade trade)
    {
        if (trade.Fees <= 0m || trade.GrossPnl == 0m) return null;
        var share = 100m * trade.Fees / Math.Abs(trade.GrossPnl);
        if (share < 10m) return null;
        return new ReportCardItem("fees", "Fees", $"{share:0}% of gross",
            $"{DayStatistics.Money(trade.Fees)} on {DayStatistics.Money(trade.GrossPnl)} gross", share >= 30m ? "warn" : "neutral");
    }

    private static IReadOnlyList<ReportCardFlag> Flags(TradeSequenceFacts fact, TradeRisk? risk, TradeReviewAnnotation? annotation, EntrySlots slots)
    {
        var trade = fact.Trade;
        var flags = new List<ReportCardFlag>();
        if (fact.QuickReentryAfterLoss) flags.Add(new("revenge", "Quick re-entry after a loss", "warn", "Entered within the revenge window of a losing exit."));
        if (fact.SizedUpAfterLoss) flags.Add(new("size-up", "Sized up after a loss", "warn", "More contracts than the losing trade just before it."));
        if (fact.FlippedAfterLoss) flags.Add(new("flip", "Flipped after a loss", "warn", "Opposite direction to a loss that had just closed."));
        if (fact.LossesInARowBefore >= DayStatistics.LosingStreakLength)
            flags.Add(new("streak", $"After {fact.LossesInARowBefore:N0} losses in a row", "warn", "Entered straight after a losing streak."));
        if (fact.AfterLossLimit) flags.Add(new("loss-limit", "After max daily loss", "warn", "Entered after the day's realized loss reached your limit."));
        if (fact.AfterGoal) flags.Add(new("goal", "After daily goal", "info", "Entered after the day's realized profit reached your goal."));
        if (fact.InRapidBurst) flags.Add(new("rapid", "Rapid fire", "warn", $"Part of the day's burst of {TradeSequence.RapidTradeCount}+ entries within {TradeSequence.RapidWindow.TotalMinutes:0} minutes."));
        if (Chased(trade, risk))
            flags.Add(new("chased", "Chased entry", "warn", risk is null
                ? $"Filled {ChaseTicksWithoutRisk}+ ticks worse than the entry order was first placed."
                : $"Filled {ChaseR:0%} of the planned risk or more worse than the entry order was first placed."));
        if (StopMovedAway(trade))
            flags.Add(new("stop-moved", "Stop moved away", "warn",
                $"The stop filled {Ticks(trade, trade.ExitChasePoints!.Value, signed: false)} past where it was first placed: it was moved away, or slipped badly."));
        if (risk is not null)
        {
            if (risk.ResultR(trade) < DayStatistics.BeyondStopR) flags.Add(new("beyond-stop", "Lost more than 1R", "warn", "The loss went past the planned risk."));
            var rescue = TearSheetMetrics.DefaultRiskDisciplineThresholds.RescueMaeR;
            if (trade.NetPnl > 0m && risk.MaeR(trade) >= rescue)
                flags.Add(new("rescued", "Rescued winner", "warn", $"Went {rescue.ToString("0.##", CultureInfo.CurrentCulture)}R or more against you before winning."));
            if (trade.NetPnl < 0m && risk.MfeR(trade) >= 1m) flags.Add(new("green-to-red", "Green to red", "warn", "Was 1R or more in profit before closing at a loss."));
        }
        if (slots.IsWeak(trade))
        {
            var slot = slots.SlotOf(trade);
            var totals = slots.Totals(slot);
            flags.Add(new("weak-window", "In your weak hours", "warn",
                $"Your earlier trades entered {EntrySlots.Label(slot)} average {DayStatistics.Money(totals.Net / totals.Count)} over {totals.Count:N0}."));
        }
        if (annotation is not null && TradeReviewChoices.IsReactiveState(annotation.EmotionalState))
            flags.Add(new("emotion", $"Felt {TradeReviewChoices.EmotionalStateLabel(annotation.EmotionalState)}", "warn", "From your review's emotional state."));
        return flags;
    }

    private static DateOnly LocalDate(Trade trade, TimeZoneInfo timeZone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(trade.ExitUtc ?? trade.EntryUtc, timeZone).DateTime);

    private static string Instrument(Trade trade) => string.IsNullOrWhiteSpace(trade.Instrument) ? InstrumentCatalog.ExtractRoot(trade.Symbol) : trade.Instrument;

    private static string Gap(TimeSpan since) => since.TotalMinutes < 1
        ? "under a minute"
        : since.TotalHours >= 1 ? $"{(int)since.TotalHours}h {since.Minutes:00}m" : $"{(int)since.TotalMinutes} min";

    private static string R(decimal value) => value.ToString("+0.0;−0.0;0.0", CultureInfo.CurrentCulture) + "R";

    private static string Points(decimal value) => value.ToString("0.##", CultureInfo.CurrentCulture);

    private static string Ticks(Trade trade, decimal points, bool signed)
    {
        if (trade.TickSize <= 0m) return $"{(signed && points > 0m ? "+" : string.Empty)}{Points(points)} pts";
        var ticks = points / trade.TickSize;
        var text = (signed ? ticks.ToString("+0.#;−0.#;0", CultureInfo.CurrentCulture) : ticks.ToString("0.#", CultureInfo.CurrentCulture));
        return $"{text} {(Math.Abs(ticks) == 1m ? "tick" : "ticks")}";
    }
}
