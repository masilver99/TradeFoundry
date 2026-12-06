using TradeFoundry.Core;

namespace TradeFoundry.Services;

/// <summary>Finds the classified market days that describe a set of trades.</summary>
internal static class MarketDayLookup
{
    /// <summary>
    /// Classified market days before <paramref name="asOfExclusive"/> for the instrument the trades used most, falling back to
    /// ES/MES when that instrument has no bars. <paramref name="accept"/> decides whether a candidate series is good enough.
    /// Market context is optional: failures give an empty list.
    /// </summary>
    public static (IReadOnlyList<MarketDayFeature> Days, string Symbol) ForTrades(MarketProbabilityService? market, Guid journalId, DateOnly asOfExclusive,
        IReadOnlyList<Trade> trades, Func<IReadOnlyList<MarketDayFeature>, bool> accept)
    {
        if (market is null || trades.Count == 0) return (Array.Empty<MarketDayFeature>(), string.Empty);
        var root = trades
            .GroupBy(trade => InstrumentCatalog.ExtractRoot(string.IsNullOrWhiteSpace(trade.Instrument) ? trade.Symbol : trade.Instrument), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .Select(group => group.Key)
            .First();
        // ES and MES share one classified series.
        var candidates = root is "ES" or "MES" ? new string?[] { null } : new string?[] { root, null };
        try
        {
            foreach (var symbol in candidates)
            {
                var days = market.GetClassifiedDays(journalId, new MarketProbabilityQuery { Symbol = symbol, AsOfDate = asOfExclusive });
                if (days.Count > 0 && accept(days)) return (days, symbol ?? "ES/MES");
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Market context is optional.
        }
        return (Array.Empty<MarketDayFeature>(), string.Empty);
    }
}
