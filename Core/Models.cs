using System.Globalization;

namespace TradeFoundry.Core;

public static class TradeFoundryConstants
{
    public const string OwnerUserId = "owner";
    public const string SierraChart = "sierra_chart";
    public const string TradingView = "tradingview";
    public const string NinjaTrader = "ninjatrader";
    public const string Benchmark = "benchmark";
    public const string Ohlcv = "ohlcv";
    public const string YahooFinanceBenchmarkSource = "Yahoo Finance chart API";
    public const string SierraFills = "Sierra Chart fills";
    public const string SierraOhlcBars = "Sierra Chart OHLC bars";
    public const string TradingViewAccount = "TradingView account history";
    public const string TradingViewStrategy = "TradingView Strategy Tester";
    public const string NinjaTraderTrades = "NinjaTrader Trade Performance trades";
    /// <summary>Grouping policy for trades whose pairing was defined by the source application.</summary>
    public const string SourceDefinedGrouping = "source_defined";
    public const string OhlcvBars = "OHLCV bars";
    public const string BenchmarkSeries = "Benchmark daily series";

    /// <summary>
    /// Explains why counts differ when some trades were paired by the source application
    /// (for example NinjaTrader) instead of TradeFoundry's flat-to-flat grouping.
    /// </summary>
    public static string SourceDefinedTradeNotice(int sourceDefinedTrades, int totalTrades)
    {
        if (sourceDefinedTrades <= 0) return string.Empty;
        var scope = sourceDefinedTrades >= totalTrades
            ? (sourceDefinedTrades == 1 ? "This trade uses" : $"All {sourceDefinedTrades:N0} trades use")
            : $"{sourceDefinedTrades:N0} of {totalTrades:N0} trades use";
        return $"{scope} source-defined pairing from NinjaTrader. A scaled position can appear as several trades, so trade counts, win rate, and per-trade averages differ from flat-to-flat positions; total P&L is unaffected.";
    }

    public static string SourceApplicationName(string key) => key switch
    {
        SierraChart => "Sierra Chart",
        TradingView => "TradingView",
        NinjaTrader => "NinjaTrader",
        Benchmark => "Benchmark series",
        Ohlcv => "OHLCV bars",
        _ => string.IsNullOrWhiteSpace(key) ? "Unknown source" : key
    };
}

public sealed class AppUser
{
    public string Id { get; init; } = TradeFoundryConstants.OwnerUserId;
    public string DisplayName { get; init; } = "Owner";
}

public sealed class Journal
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string ExecutionContext { get; init; } = "live";
    public string Labels { get; init; } = string.Empty;
    public string DescriptionLexicalStateJson { get; init; } = string.Empty;
    public string TimeZone { get; init; } = "UTC";
    public string Currency { get; init; } = "USD";
    public string GroupingPolicy { get; init; } = "flat_to_flat";
    public decimal? StartingEquity { get; init; }
    public string ImportWatchDirectory { get; init; } = string.Empty;
    public string ImportWatchFile { get; init; } = string.Empty;
    public bool ImportWatchFileEnabled { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
}

public sealed class MaeTargetSettings
{
    public decimal? DefaultPerContract { get; init; }
    public IReadOnlyDictionary<string, decimal> InstrumentTargets { get; init; }
        = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

    public decimal? Resolve(string instrument)
    {
        var root = InstrumentCatalog.ExtractRoot(instrument);
        return InstrumentTargets.TryGetValue(root, out var target) ? target : DefaultPerContract;
    }
}

/// <summary>
/// Personal daily guardrails used by the day statistics. Review-only: nothing here places or blocks orders.
/// </summary>
public sealed class DailyLimitSettings
{
    public const int DefaultRevengeWindowMinutes = 5;
    public const int MaxRevengeWindowMinutes = 240;

    /// <summary>The realized loss, as a positive amount, after which the day should stop. Null when not set.</summary>
    public decimal? MaxDailyLoss { get; init; }
    /// <summary>The realized profit, as a positive amount, at which the day is done. Null when not set.</summary>
    public decimal? DailyProfitGoal { get; init; }
    /// <summary>An entry this many minutes or fewer after a losing exit counts as a possible revenge trade.</summary>
    public int RevengeWindowMinutes { get; init; } = DefaultRevengeWindowMinutes;
}

public sealed class WatchedImportFileStatus
{
    public Guid JournalId { get; init; }
    public string FilePath { get; init; } = string.Empty;
    public string ContentHash { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public DateTimeOffset UpdatedUtc { get; init; }
    public Guid? ImportBatchId { get; init; }
}

public sealed class WatchedImportRequest
{
    public Guid JournalId { get; init; }
    public string FilePath { get; init; } = string.Empty;
    public string ContentHash { get; init; } = string.Empty;
}

public sealed class ImportBatch
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string SourceApplication { get; init; } = string.Empty;
    public string SourceType { get; init; } = string.Empty;
    public DateTimeOffset ImportedUtc { get; init; }
    public int TotalRows { get; init; }
    public int NewRows { get; init; }
    public int DuplicateRows { get; init; }
    public string Status { get; init; } = "completed";
    public string Message { get; init; } = string.Empty;
}

public sealed class Fill
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public Guid ImportBatchId { get; init; }
    public string SourceType { get; init; } = string.Empty;
    public string SourceKey { get; init; } = string.Empty;
    public string ActivityType { get; init; } = "Fills";
    public string OrderActionSource { get; init; } = string.Empty;
    public DateTimeOffset EventUtc { get; init; }
    public DateTimeOffset? TransactionUtc { get; init; }
    public string SourceTimeText { get; init; } = string.Empty;
    public string SourceTimeframe { get; init; } = string.Empty;
    public string Symbol { get; init; } = string.Empty;
    public string Account { get; init; } = string.Empty;
    public string Side { get; init; } = string.Empty;
    public int Quantity { get; init; }
    public decimal Price { get; init; }
    public decimal? Price2 { get; init; }
    public int? FilledQuantity { get; init; }
    public string OpenClose { get; init; } = string.Empty;
    public string OrderType { get; init; } = string.Empty;
    public string OrderStatus { get; init; } = string.Empty;
    public string ParentOrderId { get; init; } = string.Empty;
    public decimal? High { get; init; }
    public decimal? Low { get; init; }
    public string Note { get; init; } = string.Empty;
    public int? PositionQuantity { get; init; }
    public string OrderId { get; init; } = string.Empty;
    public string ServiceOrderId { get; init; } = string.Empty;
    public string ExchangeOrderId { get; init; } = string.Empty;
    public string FillExecutionId { get; init; } = string.Empty;
    public string ClientOrderId { get; init; } = string.Empty;
    public string TimeInForce { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public bool? IsAutomated { get; init; }
    public decimal? AccountBalance { get; init; }
    public decimal Fees { get; init; }
    public decimal? ExchangeFeePerContract { get; init; }
    public decimal? NfaFeePerContract { get; init; }
    public decimal? ClearingFeePerContract { get; init; }
    public int RowNumber { get; init; }
    public string Instrument { get; init; } = string.Empty;
    public decimal PointValue { get; init; }
    public decimal TickSize { get; init; }
}

public sealed record TradeFillEvidence(DateTimeOffset EventUtc, string Side, int Quantity, decimal Price, decimal Fees, string SourceType);

public sealed class OrderEvent
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public Guid ImportBatchId { get; init; }
    public string SourceType { get; init; } = string.Empty;
    public string SourceKey { get; init; } = string.Empty;
    public string OrderActionSource { get; init; } = string.Empty;
    public DateTimeOffset EventUtc { get; init; }
    public DateTimeOffset? TransactionUtc { get; init; }
    public string SourceTimeText { get; init; } = string.Empty;
    public string Symbol { get; init; } = string.Empty;
    public string Account { get; init; } = string.Empty;
    public string InternalOrderId { get; init; } = string.Empty;
    public string ServiceOrderId { get; init; } = string.Empty;
    public string ParentOrderId { get; init; } = string.Empty;
    public string ExchangeOrderId { get; init; } = string.Empty;
    public string FillExecutionId { get; init; } = string.Empty;
    public string OrderType { get; init; } = string.Empty;
    public string OrderStatus { get; init; } = string.Empty;
    public string Side { get; init; } = string.Empty;
    public string OpenClose { get; init; } = string.Empty;
    public decimal? Price { get; init; }
    public decimal? Price2 { get; init; }
    public int? Quantity { get; init; }
    public int? FilledQuantity { get; init; }
    public decimal? FillPrice { get; init; }
    public int? PositionQuantity { get; init; }
    public string Note { get; init; } = string.Empty;
    public string ClientOrderId { get; init; } = string.Empty;
    public string TimeInForce { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public bool? IsAutomated { get; init; }
    public decimal Fees { get; init; }
    public int RowNumber { get; init; }
    public string Instrument { get; init; } = string.Empty;
}

/// <summary>The few order-event fields that order-lifecycle statistics read, so they can be loaded without the rest.</summary>
public sealed record OrderLifecycleEvent(
    string Account,
    string Symbol,
    string InternalOrderId,
    string SourceKey,
    DateTimeOffset EventUtc,
    int RowNumber,
    string OrderStatus,
    string OrderActionSource)
{
    public static OrderLifecycleEvent From(OrderEvent orderEvent) => new(
        orderEvent.Account, orderEvent.Symbol, orderEvent.InternalOrderId, orderEvent.SourceKey,
        orderEvent.EventUtc, orderEvent.RowNumber, orderEvent.OrderStatus, orderEvent.OrderActionSource);
}

public sealed class AccountBalanceEvent
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public Guid ImportBatchId { get; init; }
    public string SourceType { get; init; } = string.Empty;
    public string SourceKey { get; init; } = string.Empty;
    public DateTimeOffset EventUtc { get; init; }
    public DateTimeOffset? TransactionUtc { get; init; }
    public string SourceTimeText { get; init; } = string.Empty;
    public string Account { get; init; } = string.Empty;
    public decimal? Balance { get; init; }
    public string Note { get; init; } = string.Empty;
    public int RowNumber { get; init; }
}

public sealed class BenchmarkPoint
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public Guid? ImportBatchId { get; init; }
    public Guid SeriesId { get; init; }
    public string SourceType { get; init; } = string.Empty;
    public string SourceKey { get; init; } = string.Empty;
    public string Symbol { get; init; } = string.Empty;
    public string Provider { get; init; } = string.Empty;
    public DateTimeOffset EventUtc { get; init; }
    public decimal Value { get; init; }
    public string SourceTimeText { get; init; } = string.Empty;
    public int RowNumber { get; init; }
}

public sealed class BenchmarkSeriesStatus
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public string Symbol { get; init; } = string.Empty;
    public string Interval { get; init; } = "1d";
    public string Provider { get; init; } = string.Empty;
    public string SourceUrl { get; init; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset? LastFetchedUtc { get; init; }
    public DateTimeOffset? LastAttemptedUtc { get; init; }
    public DateOnly? RequestedStart { get; init; }
    public DateOnly? RequestedEnd { get; init; }
    public string LastError { get; init; } = string.Empty;
    public int PointCount { get; init; }
    public DateOnly? FirstDate { get; init; }
    public DateOnly? LastDate { get; init; }

    public bool IsAutomatic => Provider.Equals(TradeFoundryConstants.YahooFinanceBenchmarkSource, StringComparison.OrdinalIgnoreCase);
}

public sealed class BenchmarkDownloadPoint
{
    public DateTimeOffset EventUtc { get; init; }
    public decimal Value { get; init; }
    public string SourceTimeText { get; init; } = string.Empty;
}

public sealed class Trade
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public Guid? ImportBatchId { get; init; }
    public string SourceType { get; init; } = string.Empty;
    public string SourceKey { get; init; } = string.Empty;
    public string GroupingPolicy { get; init; } = "flat_to_flat";
    public int Sequence { get; init; }
    public string Symbol { get; init; } = string.Empty;
    public string Account { get; init; } = string.Empty;
    public string Direction { get; init; } = string.Empty;
    public DateTimeOffset EntryUtc { get; init; }
    public DateTimeOffset? ExitUtc { get; init; }
    public decimal EntryPrice { get; init; }
    public decimal? ExitPrice { get; init; }
    public int Quantity { get; init; }
    public int ClosedQuantity { get; init; }
    public decimal GrossPoints { get; init; }
    public decimal AveragePoints { get; init; }
    public decimal GrossPnl { get; init; }
    public decimal ExchangeFees { get; init; }
    public decimal NfaFees { get; init; }
    public decimal ClearingFees { get; init; }
    public decimal Fees { get; init; }
    public decimal NetPnl { get; init; }
    public decimal? MaePoints { get; init; }
    public decimal? MfePoints { get; init; }
    public decimal PointValue { get; init; }
    public decimal TickSize { get; init; }
    public decimal? InitialStopPrice { get; init; }
    public decimal? InitialTargetPrice { get; init; }
    public decimal? InitialRiskPoints { get; init; }
    public decimal? InitialRiskCurrency { get; init; }
    public decimal? RMultiple { get; init; }
    public string ExitType { get; init; } = string.Empty;
    public decimal? EntryOrderPrice { get; init; }
    public decimal? ExitOrderPrice { get; init; }
    public decimal? EntryChasePoints { get; init; }
    public decimal? ExitChasePoints { get; init; }
    public string Status { get; init; } = "closed";
    public string Note { get; init; } = string.Empty;
    public string Instrument { get; init; } = string.Empty;
    public string ReviewKey { get; init; } = string.Empty;
    public string SourceTimeframe { get; init; } = string.Empty;
    public string Strategy { get; init; } = string.Empty;
    public string EntryName { get; init; } = string.Empty;
    public string ExitName { get; init; } = string.Empty;
    public bool IsSourceDefined => GroupingPolicy.Equals(TradeFoundryConstants.SourceDefinedGrouping, StringComparison.OrdinalIgnoreCase);
    public bool HasReviewImages { get; init; }
    public bool HasReviewNotes { get; init; }
    public TimeSpan? Duration => ExitUtc.HasValue ? ExitUtc.Value - EntryUtc : null;
    public TimeSpan? TimeInTrade => Duration;
    public double? TimeInTradeSeconds => Duration?.TotalSeconds;
    public bool IsWinner => NetPnl > 0m;
}

public sealed class McpAccessToken
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string TokenPrefix { get; init; } = string.Empty;
    public string Scopes { get; init; } = "read";
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset? LastUsedUtc { get; init; }
    public DateTimeOffset? RevokedUtc { get; init; }
    public IReadOnlyList<Guid> JournalIds { get; init; } = Array.Empty<Guid>();
    public bool IsRevoked => RevokedUtc.HasValue;
}

public sealed class CreatedMcpAccessToken
{
    public McpAccessToken Token { get; init; } = new();
    public string Secret { get; init; } = string.Empty;
}

public sealed class Bar
{
    public Guid Id { get; init; }
    public Guid SeriesId { get; init; }
    public string Symbol { get; init; } = string.Empty;
    public string Interval { get; init; } = "source";
    public DateTimeOffset EventUtc { get; init; }
    public decimal Open { get; init; }
    public decimal High { get; init; }
    public decimal Low { get; init; }
    public decimal Close { get; init; }
    public long? Volume { get; init; }
    public long? NumberOfTrades { get; init; }
    public long? BidVolume { get; init; }
    public long? AskVolume { get; init; }
}

public class BarSeriesAvailability
{
    public string Symbol { get; init; } = string.Empty;
    public string Interval { get; init; } = BarIntervals.Source;
    public int IntervalMinutes { get; init; }
    public DateTimeOffset? FirstEventUtc { get; init; }
    public DateTimeOffset? LastEventUtc { get; init; }
    public bool HasBars => FirstEventUtc.HasValue;
    public string Label => BarIntervals.Label(Interval);
    internal IReadOnlyList<string> SourceSeriesIds { get; init; } = Array.Empty<string>();
}

public sealed class BarSeriesInfo : BarSeriesAvailability
{
    public long BarCount { get; init; }
}

public sealed class BarQueryResult
{
    public IReadOnlyList<Bar> Bars { get; init; } = Array.Empty<Bar>();
    public IReadOnlyList<BarSeriesAvailability> AvailableSeries { get; init; } = Array.Empty<BarSeriesAvailability>();
    public string RequestedInterval { get; init; } = BarIntervals.Source;
    public string ResolvedInterval { get; init; } = BarIntervals.Source;
    public bool IsConsolidated { get; init; }
    public bool IsCoarserThanRequested { get; init; }
    public string AvailabilityNote { get; init; } = string.Empty;
}

public sealed class BarHistoryPage
{
    public IReadOnlyList<Bar> Bars { get; init; } = Array.Empty<Bar>();
    public string ResolvedInterval { get; init; } = BarIntervals.Source;
    public bool HasMore { get; init; }
}

public sealed class OhlcCalendar
{
    public DateOnly StartMonth { get; init; }
    public IReadOnlyList<OhlcCalendarMonth> Months { get; init; } = Array.Empty<OhlcCalendarMonth>();
    public DateOnly PreviousStartMonth => StartMonth.AddMonths(-3);
    public DateOnly NextStartMonth => StartMonth.AddMonths(3);
    public string RangeLabel => Months.Count == 0
        ? StartMonth.ToString("MMMM yyyy", CultureInfo.InvariantCulture)
        : $"{StartMonth:MMM yyyy} – {Months[^1].Month:MMM yyyy}";
}

public sealed class OhlcCalendarMonth
{
    public DateOnly Month { get; init; }
    public IReadOnlyList<OhlcCalendarCell> Cells { get; init; } = Array.Empty<OhlcCalendarCell>();
    public string Label => Month.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
}

public sealed class OhlcCalendarCell
{
    public DateOnly? Date { get; init; }
    public string Coverage { get; init; } = "none";
    public long BarCount { get; init; }
    public int SeriesCount { get; init; }
    public string StatusLabel => Coverage switch
    {
        "full" => "Full data",
        "partial" => "Partial data",
        _ => "No data"
    };
    public string Title => !Date.HasValue
        ? string.Empty
        : $"{Date.Value.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)} · {StatusLabel} · {BarCount:N0} bar(s) across {SeriesCount} series";
}

public sealed class OhlcClearResult
{
    public long BarCount { get; init; }
    public long SeriesCount { get; init; }
    public long ImportBatchCount { get; init; }
}

public sealed class JournalOverview
{
    public Journal Journal { get; init; } = new();
    public IReadOnlyList<Trade> RecentTrades { get; init; } = Array.Empty<Trade>();
    public IReadOnlyList<ImportBatch> RecentImports { get; init; } = Array.Empty<ImportBatch>();
    public IReadOnlyList<string> Symbols { get; init; } = Array.Empty<string>();
    public IReadOnlyList<DailyPnl> DailyPnl { get; init; } = Array.Empty<DailyPnl>();
    public IReadOnlyList<EquityPoint> Equity { get; init; } = Array.Empty<EquityPoint>();
    public EquityPoint? PeakProfit { get; init; }
    public decimal? ProfitBelowPeak => PeakProfit?.CumulativePnl - NetPnl;
    /// <summary>Largest peak-to-trough decline of closed-trade cumulative net P&amp;L, measured from a zero starting balance.</summary>
    public decimal MaxDrawdown
    {
        get
        {
            decimal peak = 0m, maximum = 0m;
            foreach (var point in Equity.OrderBy(point => point.ExitUtc))
            {
                peak = Math.Max(peak, point.CumulativePnl);
                maximum = Math.Max(maximum, peak - point.CumulativePnl);
            }
            return maximum;
        }
    }
    public decimal NetPnl { get; init; }
    public decimal GrossPnl { get; init; }
    public decimal Points { get; init; }
    public decimal FeeAdjustedPoints { get; init; }
    public decimal ExchangeFees { get; init; }
    public decimal NfaFees { get; init; }
    public decimal ClearingFees { get; init; }
    public decimal Fees { get; init; }
    public decimal? StartingEquity { get; init; }
    public int ClosedTradeCount { get; init; }
    public int OpenTradeCount { get; init; }
    public int TradingDays { get; init; }
    public int WinningTrades { get; init; }
    public int LosingTrades { get; init; }
    public decimal WinRate => ClosedTradeCount == 0 ? 0m : (decimal)WinningTrades / ClosedTradeCount * 100m;
    public decimal ProfitFactor { get; init; }
    public double? EquityRSquared
    {
        get
        {
            // Fit cumulative net P&L against closed-trade order, matching the overview equity chart.
            if (Equity.Count < 3) return null;

            var meanPnl = Equity.Average(point => (double)point.CumulativePnl);
            var meanIndex = (Equity.Count - 1) / 2d;
            double covariance = 0d;
            double pnlVariance = 0d;
            double indexVariance = 0d;
            for (var index = 0; index < Equity.Count; index++)
            {
                var centeredIndex = index - meanIndex;
                var centeredPnl = (double)Equity[index].CumulativePnl - meanPnl;
                covariance += centeredIndex * centeredPnl;
                pnlVariance += centeredPnl * centeredPnl;
                indexVariance += centeredIndex * centeredIndex;
            }

            if (pnlVariance == 0d) return null;
            return Math.Clamp(covariance * covariance / (indexVariance * pnlVariance), 0d, 1d);
        }
    }
}

public sealed class EquityPoint
{
    public decimal OpeningPnl { get; init; }
    public DateTimeOffset ExitUtc { get; init; }
    public decimal CumulativePnl { get; init; }
}

public enum AccountTransactionType
{
    Deposit,
    Withdrawal,
    /// <summary>Signed balance adjustment for an incorrect recorded balance; never zero, may be negative.</summary>
    Correction
}

public sealed class AccountTransaction
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public AccountTransactionType Type { get; init; }
    public DateTimeOffset EffectiveUtc { get; init; }
    public decimal Amount { get; init; }
    public string Note { get; init; } = string.Empty;
    public int Revision { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset UpdatedUtc { get; init; }
    public DateTimeOffset? DeletedUtc { get; init; }
}

public sealed class AccountTransactionDraft
{
    public AccountTransactionType Type { get; init; }
    public DateTimeOffset EffectiveUtc { get; init; }
    public decimal Amount { get; init; }
    public string Note { get; init; } = string.Empty;
}

public sealed class AccountTransactionInput
{
    public AccountTransactionType Type { get; set; } = AccountTransactionType.Deposit;
    public DateTime EffectiveLocal { get; set; }
    public decimal Amount { get; set; }
    public string Note { get; set; } = string.Empty;
}

public sealed class AccountTransactionMutationResult
{
    public bool Saved { get; init; }
    public bool Conflict { get; init; }
    public bool NotFound { get; init; }
    public AccountTransaction? Transaction { get; init; }
}

public sealed class AccountTransactionHistoryEntry
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public Guid TransactionId { get; init; }
    public int Revision { get; init; }
    public string Action { get; init; } = string.Empty;
    public string BeforeJson { get; init; } = "{}";
    public string AfterJson { get; init; } = "{}";
    public DateTimeOffset CreatedUtc { get; init; }
}

public sealed class AccountSummary
{
    public Guid JournalId { get; init; }
    public decimal? CurrentBalance { get; init; }
    /// <summary>Latest broker-reported balance, rolled forward by any activity recorded after it; null without imported balances.</summary>
    public decimal? ReportedCurrentBalance { get; init; }
    /// <summary>The account balance to show: broker-anchored when available, otherwise calculated.</summary>
    public decimal? DisplayBalance => ReportedCurrentBalance ?? CurrentBalance;
    public bool IsBrokerAnchored => ReportedCurrentBalance.HasValue;
    public decimal? OpeningBalance { get; init; }
    public string OpeningBalanceSource { get; init; } = string.Empty;
    public decimal RealizedProfit { get; init; }
    public decimal TotalDeposits { get; init; }
    public decimal TotalWithdrawals { get; init; }
    /// <summary>Net of all signed correction entries.</summary>
    public decimal NetCorrections { get; init; }
    public decimal? RealizedTwrPercent { get; init; }
    public decimal? LatestReportedBalance { get; init; }
    public decimal? LatestReportedVariance { get; init; }
    /// <summary>Where the latest reported balance came from, e.g. "Broker statement"; null without one.</summary>
    public string? LatestReportedSource { get; init; }
    public DateTimeOffset? LatestActivityUtc { get; init; }
    public bool HasActivity { get; init; }
    public bool HasInferredBaseline { get; init; }
    public bool HasPreBaselineActivity { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
}

public sealed class AccountLedgerEntry
{
    public Guid? TransactionId { get; init; }
    public Guid? TradeId { get; init; }
    public Guid? ImportBatchId { get; init; }
    public Guid? SnapshotId { get; init; }
    public string TradeReviewKey { get; init; } = string.Empty;
    public DateTimeOffset EffectiveUtc { get; init; }
    public string Kind { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string Account { get; init; } = string.Empty;
    public decimal? Amount { get; init; }
    public decimal? CalculatedBalance { get; init; }
    public decimal? ReportedBalance { get; init; }
    public decimal? Variance { get; init; }
    public int Revision { get; init; }
    public bool IsReadOnly { get; init; }
    public bool IsOpeningBaseline { get; init; }
    public bool IsBeforeBaseline { get; init; }
    public string Note { get; init; } = string.Empty;
    /// <summary>
    /// For a derived midnight balance: the next statement's cash balance minus this balance rolled forward through the
    /// activity recorded before that statement. Zero confirms it; null means no later statement has been imported yet.
    /// </summary>
    public decimal? NextStatementDifference { get; init; }
    /// <summary>Which statement <see cref="NextStatementDifference"/> was checked against; empty without one.</summary>
    public string NextStatementDescription { get; init; } = string.Empty;
}

/// <summary>Account activity inside the journal filter's date range; balances come from the full history.</summary>
public sealed class AccountPeriodSummary
{
    /// <summary>Calculated balance just before the range, or null when nothing was recorded yet.</summary>
    public decimal? OpeningBalance { get; init; }
    public decimal? ClosingBalance { get; init; }
    /// <summary>Latest broker-reported balance before the range, rolled forward by any later recorded activity; null without one.</summary>
    public decimal? ReportedOpeningBalance { get; init; }
    /// <summary>Latest broker-reported balance before the range end, rolled forward by any later recorded activity; null without one.</summary>
    public decimal? ReportedClosingBalance { get; init; }
    /// <summary>The balance to show at the start of the range: broker-anchored when available, otherwise calculated.</summary>
    public decimal? DisplayOpeningBalance => ReportedOpeningBalance ?? OpeningBalance;
    /// <summary>The balance to show at the end of the range: broker-anchored when available, otherwise calculated.</summary>
    public decimal? DisplayClosingBalance => ReportedClosingBalance ?? ClosingBalance;
    public bool IsBrokerAnchored => ReportedClosingBalance.HasValue;
    public decimal Deposits { get; init; }
    public decimal Withdrawals { get; init; }
    /// <summary>Net of signed correction entries inside the range.</summary>
    public decimal Corrections { get; init; }
    public decimal RealizedProfit { get; init; }
    public int RealizedTradeCount { get; init; }
    public int RowCount { get; init; }
}

/// <summary>Which account-ledger rows to list. Balances always come from the full history; this only narrows the rows shown.</summary>
public static class AccountLedgerShow
{
    public const string All = "";
    public const string Manual = "manual";
    public const string Deposits = "deposit";
    public const string Withdrawals = "withdrawal";
    public const string Corrections = "correction";
    public const string Trades = "trades";
    public const string Balances = "balances";

    public static readonly IReadOnlyList<(string Value, string Label)> Options =
    [
        (All, "All activity"),
        (Manual, "Manual entries"),
        (Deposits, "Deposits"),
        (Withdrawals, "Withdrawals"),
        (Corrections, "Corrections"),
        (Trades, "Realized trades"),
        (Balances, "Balances & opening")
    ];

    /// <summary>A known filter value, or <see cref="All"/> for anything else.</summary>
    public static string Normalize(string? value)
    {
        var trimmed = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return Options.Any(option => option.Value == trimmed) ? trimmed : All;
    }

    public static bool Matches(string show, AccountLedgerEntry entry) => show switch
    {
        Manual => entry.TransactionId.HasValue,
        Deposits or Withdrawals or Corrections => entry.TransactionId.HasValue && entry.Kind == show,
        Trades => entry.TradeId.HasValue,
        Balances => !entry.TransactionId.HasValue && !entry.TradeId.HasValue,
        _ => true
    };
}

public sealed class AccountLedgerPage
{
    public AccountSummary Summary { get; init; } = new();
    /// <summary>Set when the ledger is limited to a date range.</summary>
    public AccountPeriodSummary? Period { get; init; }
    public IReadOnlyList<AccountLedgerEntry> Entries { get; init; } = Array.Empty<AccountLedgerEntry>();
    /// <summary>The <see cref="AccountLedgerShow"/> filter applied to <see cref="Entries"/>.</summary>
    public string Show { get; init; } = AccountLedgerShow.All;
    public int Page { get; init; }
    public int PageSize { get; init; }
    public int TotalCount { get; init; }
    public int PageCount => TotalCount == 0 ? 0 : (int)Math.Ceiling((double)TotalCount / PageSize);
}

public sealed class TradeQuery
{
    public Guid JournalId { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
    public string Search { get; init; } = string.Empty;
    public string Symbol { get; init; } = string.Empty;
    public string Direction { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Sort { get; init; } = "entry_desc";
    /// <summary>The journal filter, already resolved to the journal's time zone.</summary>
    public JournalFilterScope? Scope { get; init; }
}

public sealed class ImportQuery
{
    public Guid JournalId { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
    public string Search { get; init; } = string.Empty;
}

public sealed class PagedResult<T>
{
    public IReadOnlyList<T> Items { get; init; } = Array.Empty<T>();
    public int Page { get; init; }
    public int PageSize { get; init; }
    public int TotalCount { get; init; }
    public int PageCount => TotalCount == 0 ? 0 : (int)Math.Ceiling((double)TotalCount / PageSize);
}

public sealed class DailyPnl
{
    public DateOnly Date { get; init; }
    public decimal NetPnl { get; init; }
    public int TradeCount { get; init; }
}

public sealed class DailyTradeSummary
{
    public DateOnly Date { get; init; }
    public IReadOnlyList<Trade> CompletedTrades { get; init; } = Array.Empty<Trade>();
    public IReadOnlyList<Trade> OpenTrades { get; init; } = Array.Empty<Trade>();
    public decimal RealizedNetPnl => CompletedTrades.Sum(trade => trade.NetPnl);
    public decimal RealizedGrossPoints => CompletedTrades.Sum(trade => trade.GrossPoints);
    public decimal? RealizedMaeCurrency
    {
        get
        {
            var values = CompletedTrades
                .Where(trade => trade.MaePoints.HasValue)
                .Select(trade =>
                {
                    var instrument = string.IsNullOrWhiteSpace(trade.Instrument) ? trade.Symbol : trade.Instrument;
                    var pointValue = trade.PointValue > 0m ? trade.PointValue : InstrumentCatalog.Resolve(instrument).PointValue;
                    var quantity = Math.Max(1, trade.ClosedQuantity > 0 ? trade.ClosedQuantity : trade.Quantity);
                    return Math.Abs(trade.MaePoints!.Value) * pointValue * quantity;
                })
                .ToArray();
            // A daily MAE card represents the worst single completed position, not cumulative MAE across trades.
            return values.Length > 0 ? values.Max() : null;
        }
    }
    public int CompletedTradeCount => CompletedTrades.Count;
    public int OpenTradeCount => OpenTrades.Count;
    public int TotalTradeCount => CompletedTradeCount + OpenTradeCount;
}

public sealed class TradeReviewAnnotation
{
    public Guid JournalId { get; init; }
    public string ReviewKey { get; init; } = string.Empty;
    public int Revision { get; init; }
    public string ReviewNote { get; init; } = string.Empty;
    public string Setup { get; init; } = string.Empty;
    /// <summary>Current tag names, index for index with <see cref="TagIds"/>. History saved before tags had ids has only names.</summary>
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<Guid> TagIds { get; init; } = Array.Empty<Guid>();
    public decimal? PlannedEntryPrice { get; init; }
    public decimal? PlannedStopPrice { get; init; }
    public decimal? PlannedTargetPrice { get; init; }
    public decimal? PlannedRiskPoints { get; init; }
    public decimal? PlannedRiskCurrency { get; init; }
    public decimal? ExchangeFees { get; init; }
    public decimal? NfaFees { get; init; }
    public decimal? ClearingFees { get; init; }
    public decimal? AllInCommission { get; init; }
    public string PlanAdherence { get; init; } = string.Empty;
    public int? ProcessRating { get; init; }
    /// <summary>One of <see cref="TradeReviewChoices.EmotionalStates"/>, or empty.</summary>
    public string EmotionalState { get; init; } = string.Empty;
    /// <summary>A–D, or empty; see <see cref="TradeReviewChoices.Grades"/>.</summary>
    public string EntryGrade { get; init; } = string.Empty;
    public string ManagementGrade { get; init; } = string.Empty;
    public string ExitGrade { get; init; } = string.Empty;
    public string Mistakes { get; init; } = string.Empty;
    public string Lessons { get; init; } = string.Empty;
    public DateTimeOffset? UpdatedUtc { get; init; }
    public bool HasContent => !string.IsNullOrWhiteSpace(LexicalPlainText.Extract(ReviewNote))
        || !string.IsNullOrWhiteSpace(Setup)
        || Tags.Count > 0
        || PlannedEntryPrice.HasValue
        || PlannedStopPrice.HasValue
        || PlannedTargetPrice.HasValue
        || PlannedRiskPoints.HasValue
        || PlannedRiskCurrency.HasValue
        || ExchangeFees.HasValue
        || NfaFees.HasValue
        || ClearingFees.HasValue
        || AllInCommission.HasValue
        || !string.IsNullOrWhiteSpace(PlanAdherence)
        || ProcessRating.HasValue
        || !string.IsNullOrWhiteSpace(EmotionalState)
        || !string.IsNullOrWhiteSpace(EntryGrade)
        || !string.IsNullOrWhiteSpace(ManagementGrade)
        || !string.IsNullOrWhiteSpace(ExitGrade)
        || !string.IsNullOrWhiteSpace(Mistakes)
        || !string.IsNullOrWhiteSpace(Lessons);
}

public sealed class TradeReviewPatch
{
    public string ReviewNote { get; set; } = string.Empty;
    public string Setup { get; set; } = string.Empty;
    /// <summary>Comma-separated tag ids. Null (the field was not sent) leaves the tags unchanged; empty clears them.</summary>
    [System.ComponentModel.DataAnnotations.DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? TagIds { get; set; }
    public decimal? PlannedEntryPrice { get; set; }
    public decimal? PlannedStopPrice { get; set; }
    public decimal? PlannedTargetPrice { get; set; }
    public decimal? PlannedRiskPoints { get; set; }
    public decimal? PlannedRiskCurrency { get; set; }
    public decimal? ExchangeFees { get; set; }
    public decimal? NfaFees { get; set; }
    public decimal? ClearingFees { get; set; }
    public decimal? AllInCommission { get; set; }
    public string PlanAdherence { get; set; } = string.Empty;
    public int? ProcessRating { get; set; }
    public string EmotionalState { get; set; } = string.Empty;
    public string EntryGrade { get; set; } = string.Empty;
    public string ManagementGrade { get; set; } = string.Empty;
    public string ExitGrade { get; set; } = string.Empty;
    public string Mistakes { get; set; } = string.Empty;
    public string Lessons { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public int ExpectedRevision { get; set; }
}

public sealed class TradeReviewHistoryEntry
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public string ReviewKey { get; init; } = string.Empty;
    public int Revision { get; init; }
    public string Action { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public string BeforeJson { get; init; } = "{}";
    public string AfterJson { get; init; } = "{}";
    public DateTimeOffset CreatedUtc { get; init; }
}

public sealed class TradeReviewAttachment
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public string ReviewKey { get; init; } = string.Empty;
    public string StorageKey { get; init; } = string.Empty;
    public string OriginalFileName { get; init; } = string.Empty;
    public string Caption { get; init; } = string.Empty;
    public string ContentType { get; init; } = string.Empty;
    public long Length { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
}

public sealed class DailyJournalImage
{
    public Guid Id { get; init; }
    public Guid JournalId { get; init; }
    public DateOnly Date { get; init; }
    public string StorageKey { get; init; } = string.Empty;
    public string OriginalFileName { get; init; } = string.Empty;
    public string ContentType { get; init; } = string.Empty;
    public long Length { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
}

public sealed class DailyReviewTrade
{
    public Trade Trade { get; init; } = new();
    public ImportBatch? ImportBatch { get; init; }
    public TradeReviewAnnotation Annotation { get; init; } = new();
    public IReadOnlyList<TradeReviewAttachment> Attachments { get; init; } = Array.Empty<TradeReviewAttachment>();
    public IReadOnlyList<TradeReviewHistoryEntry> History { get; init; } = Array.Empty<TradeReviewHistoryEntry>();
    public TradeSetupWorkspace SetupWorkspace { get; init; } = new();
}

public sealed class DailyReviewModel
{
    public DailyReviewSummary Summary => DailyReviewSummary.Build(this);
    public Journal Journal { get; init; } = new();
    public DateOnly Date { get; init; }
    public DailyTagSet DailyTags { get; init; } = DailyTagSet.Empty(default);
    public DailyJournalEntry DailyJournal { get; init; } = new();
    public DailyRating DailyRating { get; init; } = new();
    public IReadOnlyList<DailyReviewTrade> CompletedTrades { get; init; } = Array.Empty<DailyReviewTrade>();
    public IReadOnlyList<DailyReviewTrade> OpenTrades { get; init; } = Array.Empty<DailyReviewTrade>();
    public IReadOnlyList<TradingSetupSummary> SetupDefinitions { get; init; } = Array.Empty<TradingSetupSummary>();
    public decimal RealizedNetPnl => CompletedTrades.Sum(item => item.Trade.NetPnl);
    public int CompletedTradeCount => CompletedTrades.Count;
    public int OpenTradeCount => OpenTrades.Count;
    public DateOnly? PreviousDate { get; init; }
    public DateOnly? NextDate { get; init; }
    /// <summary>Trades on this day in the direction the journal filter excludes.</summary>
    public int HiddenTradeCount { get; init; }
    /// <summary>The excluded trades are included anyway (asked for, or a direct link to one of them).</summary>
    public bool ShowingHiddenTrades { get; init; }
    /// <summary>The day falls outside the journal filter's date range (reached by a direct link).</summary>
    public bool OutsideFilterDates { get; init; }
}

public sealed class DailyJournalEntry
{
    public Guid JournalId { get; init; }
    public DateOnly Date { get; init; }
    public int Revision { get; init; }
    public string Text { get; init; } = string.Empty;
    public DateTimeOffset? UpdatedUtc { get; init; }
    public bool HasContent => !string.IsNullOrWhiteSpace(Text);
}

public sealed record TradeReviewSearchHit(
    string ReviewKey,
    string Symbol,
    string Instrument,
    string Status,
    DateTimeOffset EntryUtc,
    DateTimeOffset? ExitUtc,
    string SearchText);

public sealed record DailyJournalSearchHit(DateOnly Date, string SearchText);

public sealed class DailyJournalEntriesPage
{
    public IReadOnlyList<DailyJournalEntry> Entries { get; init; } = Array.Empty<DailyJournalEntry>();
    public bool HasMore { get; init; }
    public DateOnly? NextBefore => HasMore && Entries.Count > 0 ? Entries[^1].Date : null;
}

public sealed class DailyJournalFeedDay
{
    public DailyJournalEntry Entry { get; init; } = new();
    public DailyTradeSummary? Trading { get; init; }
}

public sealed class DailyJournalFeedPage
{
    public IReadOnlyList<DailyJournalFeedDay> Days { get; init; } = Array.Empty<DailyJournalFeedDay>();
    public bool HasMore { get; init; }
    public DateOnly? NextBefore => HasMore && Days.Count > 0 ? Days[^1].Entry.Date : null;
}

public sealed class DailyJournalSaveResult
{
    public bool Saved { get; init; }
    public bool Conflict { get; init; }
    public DailyJournalEntry Entry { get; init; } = new();
}

/// <summary>
/// A discretionary rating of the trading day as a whole (1 = poor, 5 = excellent) with the reason for it.
/// It measures how the trader judges their own process that day, not the day's P&amp;L.
/// </summary>
public sealed class DailyRating
{
    public const int MinRating = 1;
    public const int MaxRating = 5;
    public const int DescriptionMaxLength = 4000;

    public Guid JournalId { get; init; }
    public DateOnly Date { get; init; }
    public int Revision { get; init; }
    public int? Rating { get; init; }
    public string Description { get; init; } = string.Empty;
    public DateTimeOffset? UpdatedUtc { get; init; }
    public bool IsRated => Rating.HasValue;
    public bool IsPoor => Rating is <= 2;
    public bool IsExcellent => Rating == MaxRating;

    public static string Label(int rating) => rating switch
    {
        1 => "Poor",
        2 => "Below par",
        3 => "Acceptable",
        4 => "Good",
        5 => "Excellent",
        _ => string.Empty
    };
}

public sealed class DailyRatingSaveResult
{
    public bool Saved { get; init; }
    public bool Conflict { get; init; }
    public DailyRating Rating { get; init; } = new();
}

public sealed class TradeReviewSaveResult
{
    public bool Saved { get; init; }
    public bool Conflict { get; init; }
    public TradeReviewAnnotation Annotation { get; init; } = new();
}

public sealed class ImportResult
{
    public ImportBatch Batch { get; init; } = new();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public string? ResolvedBarInterval { get; init; }
    public string ResolvedTimeZone { get; init; } = "UTC";
}

public sealed class FillDraft
{
    public string SourceType { get; init; } = string.Empty;
    public string SourceKey { get; init; } = string.Empty;
    public string ActivityType { get; init; } = "Fills";
    public string OrderActionSource { get; init; } = string.Empty;
    public DateTimeOffset EventUtc { get; init; }
    public DateTimeOffset? TransactionUtc { get; init; }
    public string SourceTimeText { get; init; } = string.Empty;
    public string SourceTimeframe { get; init; } = string.Empty;
    public string Symbol { get; init; } = string.Empty;
    public string Account { get; init; } = string.Empty;
    public string Side { get; init; } = string.Empty;
    public int Quantity { get; init; }
    public decimal Price { get; init; }
    public decimal? Price2 { get; init; }
    public int? FilledQuantity { get; init; }
    public string OpenClose { get; init; } = string.Empty;
    public string OrderType { get; init; } = string.Empty;
    public string OrderStatus { get; init; } = string.Empty;
    public string ParentOrderId { get; init; } = string.Empty;
    public decimal? High { get; init; }
    public decimal? Low { get; init; }
    public string Note { get; init; } = string.Empty;
    public int? PositionQuantity { get; init; }
    public string OrderId { get; init; } = string.Empty;
    public string ServiceOrderId { get; init; } = string.Empty;
    public string ExchangeOrderId { get; init; } = string.Empty;
    public string FillExecutionId { get; init; } = string.Empty;
    public string ClientOrderId { get; init; } = string.Empty;
    public string TimeInForce { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public bool? IsAutomated { get; init; }
    public decimal? AccountBalance { get; init; }
    public decimal Fees { get; init; }
    public decimal? ExchangeFeePerContract { get; init; }
    public decimal? NfaFeePerContract { get; init; }
    public decimal? ClearingFeePerContract { get; init; }
    public int RowNumber { get; init; }
    public string Instrument { get; init; } = string.Empty;
    public decimal PointValue { get; init; }
    public decimal TickSize { get; init; }
}

public sealed class OrderEventDraft
{
    public string SourceType { get; init; } = string.Empty;
    public string SourceKey { get; init; } = string.Empty;
    public string OrderActionSource { get; init; } = string.Empty;
    public DateTimeOffset EventUtc { get; init; }
    public DateTimeOffset? TransactionUtc { get; init; }
    public string SourceTimeText { get; init; } = string.Empty;
    public string Symbol { get; init; } = string.Empty;
    public string Account { get; init; } = string.Empty;
    public string InternalOrderId { get; init; } = string.Empty;
    public string ServiceOrderId { get; init; } = string.Empty;
    public string ParentOrderId { get; init; } = string.Empty;
    public string ExchangeOrderId { get; init; } = string.Empty;
    public string FillExecutionId { get; init; } = string.Empty;
    public string OrderType { get; init; } = string.Empty;
    public string OrderStatus { get; init; } = string.Empty;
    public string Side { get; init; } = string.Empty;
    public string OpenClose { get; init; } = string.Empty;
    public decimal? Price { get; init; }
    public decimal? Price2 { get; init; }
    public int? Quantity { get; init; }
    public int? FilledQuantity { get; init; }
    public decimal? FillPrice { get; init; }
    public int? PositionQuantity { get; init; }
    public string Note { get; init; } = string.Empty;
    public string ClientOrderId { get; init; } = string.Empty;
    public string TimeInForce { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public bool? IsAutomated { get; init; }
    public decimal Fees { get; init; }
    public int RowNumber { get; init; }
    public string Instrument { get; init; } = string.Empty;
}

public sealed class AccountBalanceDraft
{
    public string SourceType { get; init; } = string.Empty;
    public string SourceKey { get; init; } = string.Empty;
    public DateTimeOffset EventUtc { get; init; }
    public DateTimeOffset? TransactionUtc { get; init; }
    public string SourceTimeText { get; init; } = string.Empty;
    public string Account { get; init; } = string.Empty;
    public decimal? Balance { get; init; }
    public string Note { get; init; } = string.Empty;
    public int RowNumber { get; init; }
}

public sealed class BenchmarkPointDraft
{
    public string SourceType { get; init; } = TradeFoundryConstants.BenchmarkSeries;
    public string SourceKey { get; init; } = string.Empty;
    public string Symbol { get; init; } = "SPY";
    public DateTimeOffset EventUtc { get; init; }
    public decimal Value { get; init; }
    public string SourceTimeText { get; init; } = string.Empty;
    public int RowNumber { get; init; }
}

public sealed class BarDraft
{
    public string Symbol { get; init; } = string.Empty;
    public string Interval { get; init; } = "source";
    public DateTimeOffset EventUtc { get; init; }
    public decimal Open { get; init; }
    public decimal High { get; init; }
    public decimal Low { get; init; }
    public decimal Close { get; init; }
    public long? Volume { get; init; }
    public long? NumberOfTrades { get; init; }
    public long? BidVolume { get; init; }
    public long? AskVolume { get; init; }
}

public sealed class ImportedTradeDraft
{
    public string SourceType { get; init; } = TradeFoundryConstants.TradingViewStrategy;
    public string SourceKey { get; init; } = string.Empty;
    public string Symbol { get; init; } = string.Empty;
    public string Account { get; init; } = "TradingView";
    public string Direction { get; init; } = "Long";
    public DateTimeOffset EntryUtc { get; init; }
    public DateTimeOffset? ExitUtc { get; init; }
    public decimal EntryPrice { get; init; }
    public decimal? ExitPrice { get; init; }
    public int Quantity { get; init; }
    public decimal GrossPoints { get; init; }
    public decimal GrossPnl { get; init; }
    public decimal ExchangeFees { get; init; }
    public decimal NfaFees { get; init; }
    public decimal ClearingFees { get; init; }
    public decimal Fees { get; init; }
    public decimal NetPnl { get; init; }
    public decimal? InitialStopPrice { get; init; }
    public decimal? InitialTargetPrice { get; init; }
    public decimal? InitialRiskPoints { get; init; }
    public decimal? InitialRiskCurrency { get; init; }
    public decimal? RMultiple { get; init; }
    public string ExitType { get; init; } = string.Empty;
    public string Note { get; init; } = string.Empty;
    public string Instrument { get; init; } = string.Empty;
    public decimal PointValue { get; init; }
    public decimal TickSize { get; init; }
    public string SourceTimeframe { get; init; } = string.Empty;
    /// <summary>Per-contract adverse excursion in price points; null when the source did not report it.</summary>
    public decimal? MaePoints { get; init; }
    /// <summary>Per-contract favorable excursion in price points; null when the source did not report it.</summary>
    public decimal? MfePoints { get; init; }
    public string Strategy { get; init; } = string.Empty;
    public string EntryName { get; init; } = string.Empty;
    public string ExitName { get; init; } = string.Empty;
    /// <summary>Source-relative ordering hint (for example the report row number); not part of identity.</summary>
    public int Sequence { get; init; }
}

public sealed class ParsedRecord
{
    public string SourceType { get; init; } = string.Empty;
    public string SourceKey { get; init; } = string.Empty;
    public int RowNumber { get; init; }
    public string PayloadJson { get; init; } = "{}";
    public FillDraft? Fill { get; init; }
    public OrderEventDraft? OrderEvent { get; init; }
    public AccountBalanceDraft? AccountBalance { get; init; }
    public BenchmarkPointDraft? Benchmark { get; init; }
    public BarDraft? Bar { get; init; }
    /// <summary>A source-defined trade parsed from this exact row. It is committed only when the raw row is new.</summary>
    public ImportedTradeDraft? Trade { get; init; }
}

public sealed class ParsedImport
{
    public string SourceType { get; init; } = string.Empty;
    public string SourceApplication { get; init; } = string.Empty;
    public string? ResolvedBarInterval { get; set; }
    /// <summary>When set, direct trades are stored with this grouping policy instead of the requested one.</summary>
    public string? GroupingPolicyOverride { get; init; }
    public List<ParsedRecord> Records { get; } = new();
    public List<ImportedTradeDraft> Trades { get; } = new();
    public List<string> Warnings { get; } = new();
}

public sealed class InstrumentSpec
{
    public string Root { get; init; } = string.Empty;
    public decimal TickSize { get; init; }
    public decimal PointValue { get; init; }
}

public static class NumberFormat
{
    public static string Decimal(decimal value) => value.ToString("0.####################", CultureInfo.InvariantCulture);
}
