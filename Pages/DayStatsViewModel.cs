using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Services;

namespace TradeFoundry.Pages;

/// <summary>The day statistics panel shared by Trade Review and the Daily Journal.</summary>
public sealed class DayStatsViewModel
{
    public Guid JournalId { get; init; }
    public DayStatisticsReport Report { get; init; } = new();
    /// <summary>Distinguishes element ids when more than one panel could be on a page.</summary>
    public string IdPrefix { get; init; } = "day-stats";
    public bool ChartsOpen { get; init; } = true;
    /// <summary>Where the panel is shown; each place remembers its own open or closed charts.</summary>
    public string Context { get; init; } = "day";
    public bool FilterActive { get; init; }
    public string IntradayEquityChart { get; init; } = string.Empty;
    public string TradeHeatChart { get; init; } = string.Empty;
    public string TradeNumberChart { get; init; } = string.Empty;
    public string SessionChart { get; init; } = string.Empty;
    public string GreenRateChart { get; init; } = string.Empty;
    public string TradeCountChart { get; init; } = string.Empty;
    public string RatingChart { get; init; } = string.Empty;

    /// <param name="history">Every trading day in the journal filter.</param>
    /// <param name="dayTrades">The day's trades as the page shows them; completed ones feed the statistics.</param>
    /// <param name="annotations">Review annotations by review key; read from the database when not given.</param>
    /// <param name="market">Classifies the market day; the market comparison is left out without it.</param>
    public static DayStatsViewModel Build(TradeFoundryDb database, Journal journal, DateOnly date, IReadOnlyList<DailyTradeSummary> history, IEnumerable<Trade> dayTrades, int openTradeCount, bool filterActive, string idPrefix = "day-stats", string context = "day", bool chartsOpen = true, IReadOnlyDictionary<string, TradeReviewAnnotation>? annotations = null, MarketProbabilityService? market = null)
    {
        var completed = dayTrades.Where(trade => trade.ExitUtc.HasValue && trade.Status.Equals("closed", StringComparison.OrdinalIgnoreCase)).ToArray();
        var (marketDays, marketSymbol) = LoadMarketDays(market, journal.Id, date, completed);
        var report = DayStatistics.Build(new DayStatisticsInput
        {
            Date = date,
            DayTrades = completed,
            OpenTradeCount = openTradeCount,
            History = history,
            Ratings = database.GetDailyRatings(journal.Id),
            Limits = database.GetDailyLimitSettings(journal.Id),
            TimeZoneId = journal.TimeZone,
            Annotations = annotations ?? database.GetTradeReviewAnnotations(journal.Id),
            MarketDays = marketDays,
            MarketSymbol = marketSymbol
        });
        return new DayStatsViewModel
        {
            JournalId = journal.Id,
            Report = report,
            IdPrefix = idPrefix,
            Context = context,
            ChartsOpen = chartsOpen,
            FilterActive = filterActive,
            IntradayEquityChart = ChartRenderer.DayEquity(report),
            TradeHeatChart = ChartRenderer.DayTradeHeat(report),
            TradeNumberChart = ChartRenderer.DayTradeNumber(report),
            SessionChart = ChartRenderer.DaySessionCurve(report),
            GreenRateChart = ChartRenderer.DayGreenRate(report),
            TradeCountChart = ChartRenderer.DayTradeCountScatter(report),
            RatingChart = ChartRenderer.DayRatingScatter(report)
        };
    }

    /// <summary>
    /// Classified market days for the instrument the day traded most, falling back to ES/MES when that instrument has no bars.
    /// Only days through <paramref name="date"/> are classified, so the day reads as it did then.
    /// </summary>
    private static (IReadOnlyList<MarketDayFeature> Days, string Symbol) LoadMarketDays(MarketProbabilityService? market, Guid journalId, DateOnly date, IReadOnlyList<Trade> trades)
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
                var days = market.GetClassifiedDays(journalId, new MarketProbabilityQuery { Symbol = symbol, AsOfDate = date.AddDays(1) });
                if (days.Any(day => day.TradeDate == date)) return (days, symbol ?? "ES/MES");
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Market context is optional; the rest of the day statistics still render.
        }
        return (Array.Empty<MarketDayFeature>(), string.Empty);
    }
}
