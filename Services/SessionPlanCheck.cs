using System.Globalization;
using TradeFoundry.Core;

namespace TradeFoundry.Services;

/// <summary>Compares a session plan with what the session's completed trades did. Pure; review-only.</summary>
public static class SessionPlanCheck
{
    public static IReadOnlyList<DayFlag> Check(SessionPlan plan, IEnumerable<Trade> dayTrades, string timeZoneId, IReadOnlyList<SessionPlanHistoryEntry>? history = null)
    {
        var flags = new List<DayFlag>();
        if (!plan.HasContent) return flags;
        var zone = TimeZoneCatalog.Resolve(timeZoneId);
        var trades = dayTrades
            .Where(trade => trade.ExitUtc.HasValue && trade.Status.Equals("closed", StringComparison.OrdinalIgnoreCase))
            .OrderBy(trade => trade.EntryUtc).ThenBy(trade => trade.Sequence).ToArray();
        if (trades.Length == 0)
        {
            flags.Add(new DayFlag("plan-no-trades", "No completed trades yet", "The plan is checked against completed trades.", "info"));
            return flags;
        }

        if (plan.MaxTrades is { } maxTrades)
        {
            flags.Add(trades.Length > maxTrades
                ? new DayFlag("plan-max-trades", $"Max {maxTrades} trades: took {trades.Length}", $"{trades.Length - maxTrades} over the plan", "warn")
                : new DayFlag("plan-max-trades", $"Max {maxTrades} trades: took {trades.Length}", "Within the plan", "ok"));
        }

        if (plan.StopTime is { } stop)
        {
            var late = trades.Where(trade => TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(trade.EntryUtc, zone).DateTime) >= stop).ToArray();
            var stopText = stop.ToString("HH:mm", CultureInfo.InvariantCulture);
            flags.Add(late.Length > 0
                ? new DayFlag("plan-stop-time", $"Out by {stopText}: {Plural(late.Length, "entry", "entries")} after", $"{Money(late.Sum(trade => trade.NetPnl))} on those trades", "warn")
                : new DayFlag("plan-stop-time", $"Out by {stopText}: no entries after", "Within the plan", "ok"));
        }

        if (plan.MaxLoss is { } maxLoss)
        {
            var low = RealizedLow(trades);
            flags.Add(low <= -maxLoss
                ? new DayFlag("plan-max-loss", $"Max loss {Money(maxLoss)}: the day's realized low was {Money(low)}", "Past the planned max loss", "warn")
                : new DayFlag("plan-max-loss", $"Max loss {Money(maxLoss)}: the day's realized low was {Money(low)}", "Within the plan", "ok"));
        }

        var firstEntry = trades[0].EntryUtc;
        if (history?.Where(entry => entry.Action != "conflict" && entry.Action != "experiment result" && entry.CreatedUtc > firstEntry).OrderBy(entry => entry.CreatedUtc).FirstOrDefault() is { } edit)
        {
            flags.Add(new DayFlag("plan-edited", $"Plan edited after the first entry ({TimeZoneInfo.ConvertTime(firstEntry, zone):HH:mm})",
                $"Edited at {TimeZoneInfo.ConvertTime(edit.CreatedUtc, zone):HH:mm}", "info"));
        }
        return flags;
    }

    /// <summary>The lowest point of the running sum of closed-trade net P&amp;L, in exit order; zero or below.</summary>
    public static decimal RealizedLow(IEnumerable<Trade> trades)
    {
        decimal running = 0m, low = 0m;
        foreach (var trade in TradeSequence.ExitOrder(trades))
        {
            running += trade.NetPnl;
            low = Math.Min(low, running);
        }
        return low;
    }

    private static string Plural(int count, string singular, string plural) => $"{count} {(count == 1 ? singular : plural)}";

    private static string Money(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
