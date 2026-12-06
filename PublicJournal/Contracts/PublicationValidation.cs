using System.Globalization;

namespace TradeFoundry.Publishing;

public static class PublicationValidation
{
    public static void Validate(PublicationSnapshot snapshot)
    {
        if (snapshot.SchemaVersion is not (1 or 2 or 3 or 4 or 5 or 6 or 7)) throw new InvalidOperationException("Unsupported publication schema version. Update the public website before publishing.");
        if (snapshot.JournalId == Guid.Empty || snapshot.SnapshotId == Guid.Empty || snapshot.GeneratedUtc == default || snapshot.AsOfDate == default)
            throw new InvalidOperationException("Publication identity or date is missing.");
        if (string.IsNullOrWhiteSpace(snapshot.Title) || snapshot.Title.Length > 150 || snapshot.Introduction is null || snapshot.Introduction.Length > 5000
            || snapshot.Currency is null || snapshot.Currency.Length != 3 || !snapshot.Currency.All(char.IsAsciiLetter)
            || string.IsNullOrWhiteSpace(snapshot.TimeZone) || snapshot.TimeZone.Length > 100)
            throw new InvalidOperationException("Invalid public title, introduction, currency, or timezone.");
        if (snapshot.Days is null || snapshot.Months is null || snapshot.Equity is null || snapshot.Images is null || snapshot.Dashboard is null
            || snapshot.Days.Count > 100_000 || snapshot.Images.Count > 10_000)
            throw new InvalidOperationException("Publication collections are missing or too large.");
        if (snapshot.IntroductionContent is null) throw new InvalidOperationException("Introduction content is missing.");
        PublicationContent.Validate(snapshot.IntroductionContent, new HashSet<string>());
        var imageIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var image in snapshot.Images)
        {
            if (image is null || !Guid.TryParseExact(image.Id, "N", out _) || !imageIds.Add(image.Id)
                || image.Content is null || image.Content.Length is <= 0 or > PublicationJson.MaxImageBytes || !ValidImage(image.ContentType, image.Content))
                throw new InvalidOperationException("Images must have unique IDs and valid PNG, JPEG, or WebP content, at most 10 MB each.");
        }
        var dates = new HashSet<DateOnly>();
        var tradeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var day in snapshot.Days)
        {
            if (day is null || day.Date == default || !dates.Add(day.Date) || day.Trades is null || day.Content is null)
                throw new InvalidOperationException("Invalid or duplicate publication day.");
            if (day.Trades.Any(t => t is null || string.IsNullOrWhiteSpace(t.Symbol) || t.Symbol.Length > 100
                || t.Direction is null || t.Direction.Length > 30 || t.Quantity <= 0)
                || day.NetPnl != day.Trades.Sum(t => t.NetPnl)
                || day.Wins != day.Trades.Count(t => t.NetPnl > 0) || day.Losses != day.Trades.Count(t => t.NetPnl < 0)
                || day.Breakevens != day.Trades.Count(t => t.NetPnl == 0))
                throw new InvalidOperationException("Daily totals do not match the published trade summaries.");
            if (day.IntradayLow is { } low)
            {
                if (snapshot.SchemaVersion < 6) throw new InvalidOperationException("Intraday lows require publication schema version 6.");
                if (day.Trades.Count == 0 || low > 0 || low > day.NetPnl)
                    throw new InvalidOperationException("An intraday low must belong to a trading day and sit at or below both zero and the day's net P&L.");
            }
            PublicationContent.Validate(day.Content, imageIds);
            foreach (var trade in day.Trades)
            {
                if (trade.JournalContent is null || (snapshot.SchemaVersion < 3 && trade.JournalContent.Count > 0))
                    throw new InvalidOperationException("Trade journal entries require publication schema version 3.");
                PublicationContent.Validate(trade.JournalContent, imageIds);
                if (trade.Setup is { } setup) ValidateSetup(setup, snapshot.SchemaVersion);
                if (trade.Chart is { } chart) ValidateChart(chart, snapshot.SchemaVersion);
                ValidateExecution(trade, snapshot.SchemaVersion);
                if (snapshot.SchemaVersion >= 7 ? trade.Id is null || !IsTradeId(trade.Id) || !tradeIds.Add(trade.Id) : trade.Id is not null)
                    throw new InvalidOperationException("Schema version 7 trades need unique permalink IDs of 12 to 32 lowercase letters and digits; older schemas have none.");
            }
        }
        var months = snapshot.Days.GroupBy(d => new DateOnly(d.Date.Year, d.Date.Month, 1))
            .Select(g => new PublicationMonth(g.Key, g.Sum(d => d.NetPnl), g.Sum(d => d.Trades.Count))).OrderBy(m => m.Month).ToArray();
        // Opening balances are informational, so compare only the derived totals.
        if (!months.SequenceEqual(snapshot.Months.OrderBy(m => m.Month).Select(m => m with { OpeningBalance = null })))
            throw new InvalidOperationException("Monthly totals do not match published days.");
        if (snapshot.SchemaVersion < 5 && snapshot.Months.Any(m => m.OpeningBalance.HasValue))
            throw new InvalidOperationException("Monthly opening balances require publication schema version 5.");
        if (snapshot.Benchmark is { } benchmark) ValidateBenchmark(benchmark, snapshot.SchemaVersion);
        if (snapshot.TearSheet is { } tearSheet) ValidateTearSheet(tearSheet, snapshot.SchemaVersion);
        decimal cumulative = 0;
        var equity = snapshot.Days.Where(d => d.Trades.Count > 0).OrderBy(d => d.Date)
            .Select(d => new PublicationEquityPoint(d.Date, cumulative += d.NetPnl)).ToArray();
        if (!equity.SequenceEqual(snapshot.Equity)) throw new InvalidOperationException("Equity points do not match daily realized P&L.");
        var trades = snapshot.Days.SelectMany(d => d.Trades).ToArray();
        var profit = trades.Where(t => t.NetPnl > 0).Sum(t => t.NetPnl);
        var loss = -trades.Where(t => t.NetPnl < 0).Sum(t => t.NetPnl);
        var dashboard = snapshot.Dashboard;
        if (dashboard.LifetimeNetPnl != trades.Sum(t => t.NetPnl) || dashboard.CompletedTrades != trades.Length
            || dashboard.CurrentMonthNetPnl != snapshot.Days.Where(d => d.Date.Year == snapshot.AsOfDate.Year && d.Date.Month == snapshot.AsOfDate.Month).Sum(d => d.NetPnl)
            || dashboard.WinRate != (trades.Length == 0 ? (decimal?)null : (decimal)trades.Count(t => t.NetPnl > 0) / trades.Length * 100m)
            || dashboard.ProfitFactor != (loss == 0 ? (decimal?)null : profit / loss)
            || dashboard.BalanceNote is null || dashboard.BalanceNote.Length > 1000)
            throw new InvalidOperationException("Dashboard metrics do not match the published trading history.");
    }

    /// <summary>A published trade's permalink ID: 12 to 32 lowercase ASCII letters and digits.</summary>
    public static bool IsTradeId(string? value) => value is { Length: >= 12 and <= 32 } && value.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9'));

    /// <summary>A shared image's ID: 32 lowercase hexadecimal digits.</summary>
    public static bool IsShareMediaId(string? value) => value is { Length: 32 } && value.All(c => c is (>= 'a' and <= 'f') or (>= '0' and <= '9'));

    public static void ValidateShareMedia(string id, ShareMediaUpload upload)
    {
        if (!IsShareMediaId(id)) throw new InvalidOperationException("Shared image IDs are 32 lowercase hexadecimal digits.");
        if (upload.Content is null || upload.Content.Length is <= 0 or > PublicationJson.MaxShareMediaBytes || upload.ContentType is not ("image/png" or "image/jpeg")
            || !ValidImage(upload.ContentType, upload.Content))
            throw new InvalidOperationException("Shared images must be valid PNG or JPEG files of at most 8 MB.");
        if (upload.TradeId is not null && !IsTradeId(upload.TradeId)) throw new InvalidOperationException("Invalid trade permalink ID.");
        if (upload.TradeId is not null && upload.Date is not null) throw new InvalidOperationException("A shared image belongs to a trade or a day, not both.");
        if (upload.Alt is null || upload.Alt.Length > 1000) throw new InvalidOperationException("Image descriptions are limited to 1,000 characters.");
    }

    private static void ValidateExecution(PublicationTrade trade, int version)
    {
        if (trade.EntryUtc is null && trade.ExitUtc is null && trade.EntryPrice is null && trade.ExitPrice is null) return;
        if (version < 5 || trade.EntryUtc is not { } entry || trade.ExitUtc is not { } exit || trade.EntryPrice is null || trade.ExitPrice is null
            || entry > exit || entry.Year < 1990 || exit.Year > 9999)
            throw new InvalidOperationException("Published trade executions need both times and prices, entry before exit, and schema version 5.");
    }

    private static void ValidateBenchmark(PublicationBenchmark benchmark, int version)
    {
        if (version < 5 || string.IsNullOrWhiteSpace(benchmark.Symbol) || benchmark.Symbol.Length > 32 || benchmark.Points is null || benchmark.Points.Count > 20_000)
            throw new InvalidOperationException("Invalid published benchmark. Benchmarks require schema version 5.");
        DateOnly previous = default;
        foreach (var point in benchmark.Points)
        {
            if (point is null || point.Date <= previous || point.Close <= 0)
                throw new InvalidOperationException("Published benchmark closes must be positive and in date order.");
            previous = point.Date;
        }
    }

    private static void ValidateTearSheet(List<PublicationMetricGroup> groups, int version)
    {
        if (version < 5 || groups.Count > 20) throw new InvalidOperationException("Invalid published tear sheet. Tear sheets require schema version 5.");
        foreach (var group in groups)
        {
            if (group is null || string.IsNullOrWhiteSpace(group.Title) || group.Title.Length > 120 || group.Description is null || group.Description.Length > 500
                || group.Metrics is null || group.Metrics.Count > 60)
                throw new InvalidOperationException("Invalid published tear-sheet group.");
            foreach (var metric in group.Metrics)
                if (metric is null || string.IsNullOrWhiteSpace(metric.Label) || metric.Label.Length > 120 || metric.Value is null || metric.Value.Length > 60
                    || metric.Note is null || metric.Note.Length > 300 || metric.Tone is not ("positive" or "negative" or "neutral" or "warning"))
                    throw new InvalidOperationException("Invalid published tear-sheet indicator.");
        }
    }

    private static void ValidateSetup(PublicationTradeSetupInfo info, int version)
    {
        if (version < 4 || info.Label is null || info.Label.Length > 240 || info.Definitions is null)
            throw new InvalidOperationException("Invalid published trade setup. Setup information requires schema version 4.");
        foreach (var setup in info.Definitions)
        {
            if (setup is null || string.IsNullOrWhiteSpace(setup.Name) || setup.Name.Length > 120 || setup.Version < 1
                || setup.Role is not ("Primary" or "Secondary") || setup.Criteria is null)
                throw new InvalidOperationException("Invalid published setup definition.");
            foreach (var criterion in setup.Criteria)
                if (criterion is null || string.IsNullOrWhiteSpace(criterion.Name) || criterion.Name.Length > 240
                    || criterion.Type is not ("Required" or "Supporting" or "Disqualifier" or "Context")
                    || criterion.Stage is not ("Context" or "Setup" or "Trigger" or "Management" or "Exit")
                    || criterion.State is not ("Met" or "NotMet" or "Unknown" or "NotApplicable"))
                    throw new InvalidOperationException("Invalid published setup criterion.");
        }
    }

    private static void ValidateChart(PublicationTradeChart chart, int version)
    {
        if (version < 2 || chart.Interval != "5m" || chart.Bars is null || chart.Bars.Count is < 1 or > 2000
            || chart.Entry is null || chart.Exit is null || chart.Entry.Time > chart.Exit.Time)
            throw new InvalidOperationException("Invalid published trade chart.");
        long previous = 0;
        foreach (var bar in chart.Bars)
        {
            if (bar is null || bar.Time <= previous || bar.Time > 253402300799 || bar.Volume < 0
                || bar.High < Math.Max(bar.Open, bar.Close) || bar.Low > Math.Min(bar.Open, bar.Close) || bar.Low > bar.High)
                throw new InvalidOperationException("Published candles must be ordered, unique and valid OHLCV bars.");
            previous = bar.Time;
        }
        if (!chart.Bars.Any(b => b.Time == chart.Entry.Time) || !chart.Bars.Any(b => b.Time == chart.Exit.Time))
            throw new InvalidOperationException("Published trade executions must map to published candles.");
    }

    private static bool ValidImage(string type, byte[] bytes) => type switch
    {
        "image/png" => bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "image/jpeg" => bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 }),
        "image/webp" => bytes.Length >= 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8),
        _ => false
    };
}
