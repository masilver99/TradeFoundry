using System.Globalization;

namespace TradeFoundry.Core;

/// <summary>
/// The journal-wide browsing filter: an optional date period, a trade direction, and a set of instruments.
/// A preset is stored by name and turned into dates on each request, so a remembered
/// "This month" keeps following the calendar.
/// </summary>
public sealed record JournalFilter
{
    public const string PeriodKey = "period";
    public const string FromKey = "from";
    public const string ToKey = "to";
    public const string SideKey = "side";
    public const string InstrumentKey = "instrument";
    public static readonly IReadOnlyList<string> QueryKeys = new[] { PeriodKey, FromKey, ToKey, SideKey, InstrumentKey };

    /// <summary>Caps how many instruments one filter can name, so a hand-written URL can't build an unbounded SQL IN list.</summary>
    public const int MaxInstruments = 50;

    public static readonly IReadOnlyList<(string Value, string Label)> Periods = new[]
    {
        ("all", "All dates"),
        ("this-month", "This month"),
        ("last-month", "Last month"),
        ("this-quarter", "This quarter"),
        ("this-year", "This year"),
        ("custom", "Custom range")
    };

    public static readonly JournalFilter None = new();

    /// <summary>One of <see cref="Periods"/>.</summary>
    public string Period { get; init; } = "all";

    /// <summary>Inclusive journal-local dates, only meaningful for the custom period.</summary>
    public DateOnly? CustomFrom { get; init; }
    public DateOnly? CustomTo { get; init; }

    /// <summary>all, long or short.</summary>
    public string Side { get; init; } = "all";

    /// <summary>
    /// Instrument codes (MES, NQ…), upper-case, sorted and comma-separated; empty means every instrument.
    /// Kept as one string so record equality (saved-filter matching) compares by value.
    /// </summary>
    public string Instrument { get; init; } = string.Empty;

    public IReadOnlyList<string> Instruments => Instrument.Length == 0 ? Array.Empty<string>() : Instrument.Split(',');

    public bool HasPeriod => Period != "all" && (Period != "custom" || CustomFrom.HasValue || CustomTo.HasValue);
    public bool HasSide => Side != "all";
    public bool HasInstrument => Instrument.Length > 0;
    /// <summary>Direction or instrument: the parts that choose trades rather than dates.</summary>
    public bool HasTradeCriteria => HasSide || HasInstrument;
    public bool IsActive => HasPeriod || HasSide || HasInstrument;
    public int ActiveCount => (HasPeriod ? 1 : 0) + (HasSide ? 1 : 0) + (HasInstrument ? 1 : 0);

    /// <summary>Reads query or cookie values. Unknown or malformed values fall back to "all"; a reversed custom range is swapped back.</summary>
    /// <param name="instrument">Comma-separated instrument codes (repeated query values arrive joined by commas).</param>
    public static JournalFilter Parse(string? period, string? from, string? to, string? side, string? instrument = null)
    {
        var normalizedPeriod = (period ?? string.Empty).Trim().ToLowerInvariant();
        if (!Periods.Any(item => item.Value == normalizedPeriod)) normalizedPeriod = "all";
        var fromDate = ParseDate(from);
        var toDate = ParseDate(to);
        // Dates on their own (no period) mean a custom range, so a hand-written ?from= link works.
        if (normalizedPeriod == "all" && string.IsNullOrWhiteSpace(period) && (fromDate.HasValue || toDate.HasValue)) normalizedPeriod = "custom";
        if (normalizedPeriod != "custom")
        {
            fromDate = null;
            toDate = null;
        }
        else if (fromDate.HasValue && toDate.HasValue && fromDate > toDate)
        {
            (fromDate, toDate) = (toDate, fromDate);
        }

        var normalizedSide = (side ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedSide is not ("long" or "short")) normalizedSide = "all";
        return new JournalFilter { Period = normalizedPeriod, CustomFrom = fromDate, CustomTo = toDate, Side = normalizedSide, Instrument = NormalizeInstruments(instrument) };
    }

    /// <summary>Upper-case, de-duplicated, sorted codes joined by commas. Blank entries are dropped.</summary>
    public static string NormalizeInstruments(string? value)
    {
        var codes = (value ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(InstrumentConfiguration.NormalizeCode)
            .Where(code => code.Length is > 0 and <= 32)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Take(MaxInstruments)
            .ToArray();
        return string.Join(",", codes);
    }

    /// <summary>Reads a query string written by <see cref="ToQueryString"/> (a cookie or a saved filter).</summary>
    public static JournalFilter FromQueryString(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return None;
        var values = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query);
        string? Value(string key) => values.TryGetValue(key, out var item) ? item.ToString() : null;
        return Parse(Value(PeriodKey), Value(FromKey), Value(ToKey), Value(SideKey), Value(InstrumentKey));
    }

    public static DateOnly? ParseDate(string? value)
        => DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    /// <summary>The inclusive journal-local date range for <paramref name="today"/>. Either end can be open.</summary>
    public (DateOnly? From, DateOnly? To) DateRange(DateOnly today)
    {
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var quarterStart = new DateOnly(today.Year, (today.Month - 1) / 3 * 3 + 1, 1);
        return Period switch
        {
            "this-month" => (monthStart, monthStart.AddMonths(1).AddDays(-1)),
            "last-month" => (monthStart.AddMonths(-1), monthStart.AddDays(-1)),
            "this-quarter" => (quarterStart, quarterStart.AddMonths(3).AddDays(-1)),
            "this-year" => (new DateOnly(today.Year, 1, 1), new DateOnly(today.Year, 12, 31)),
            "custom" => (CustomFrom, CustomTo),
            _ => (null, null)
        };
    }

    public static DateOnly Today(string? timeZoneId) => DateOnly.FromDateTime(TimeZoneCatalog.Convert(DateTimeOffset.UtcNow, timeZoneId).DateTime);

    /// <summary>The journal-local day a trade belongs to: exit day when closed, otherwise entry day. Shared with daily review and the calendars.</summary>
    public static DateOnly TradeDate(Trade trade, string? timeZoneId) => TradeDate(trade, TimeZoneCatalog.Resolve(timeZoneId));

    public static DateOnly TradeDate(Trade trade, TimeZoneInfo timeZone)
    {
        var completed = trade.ExitUtc.HasValue && trade.Status.Equals("closed", StringComparison.OrdinalIgnoreCase);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(completed ? trade.ExitUtc!.Value : trade.EntryUtc, timeZone).DateTime);
    }

    public string SideLabel => Side switch { "long" => "Long only", "short" => "Short only", _ => "All directions" };

    /// <summary>"MES", "MES, MNQ", or "MES +3" once the list gets long.</summary>
    public string InstrumentLabel
    {
        get
        {
            var codes = Instruments;
            return codes.Count switch
            {
                0 => "All instruments",
                <= 3 => string.Join(", ", codes),
                _ => $"{codes[0]}, {codes[1]} +{codes.Count - 2}"
            };
        }
    }

    /// <summary>Direction and instrument together ("Short only · MES"), leaving out whichever is unset.</summary>
    public string TradeCriteriaLabel => string.Join(" · ", new[] { HasSide ? SideLabel : null, HasInstrument ? InstrumentLabel : null }.Where(part => part is not null));

    /// <summary>Names the filter without resolving presets to dates ("This month · Short only · MES").</summary>
    public string Describe()
    {
        var period = !HasPeriod ? "All dates"
            : Period == "custom" ? JournalFilterScope.RangeText(CustomFrom, CustomTo)
            : Periods.First(item => item.Value == Period).Label;
        return HasInstrument ? $"{period} · {SideLabel} · {InstrumentLabel}" : $"{period} · {SideLabel}";
    }

    public bool MatchesSide(Trade trade) => !HasSide || trade.Direction.Equals(Side, StringComparison.OrdinalIgnoreCase);

    public bool MatchesInstrument(Trade trade) => !HasInstrument || Instruments.Contains(InstrumentConfiguration.NormalizeCode(trade.Instrument), StringComparer.Ordinal);

    /// <summary>Direction and instrument, ignoring dates.</summary>
    public bool MatchesTrade(Trade trade) => MatchesSide(trade) && MatchesInstrument(trade);

    public bool MatchesDate(DateOnly date, DateOnly today)
    {
        var (from, to) = DateRange(today);
        return (!from.HasValue || date >= from.Value) && (!to.HasValue || date <= to.Value);
    }

    public JournalFilterScope Scope(string? timeZoneId) => Scope(timeZoneId, Today(timeZoneId));

    public JournalFilterScope Scope(string? timeZoneId, DateOnly today)
    {
        var (from, to) = DateRange(today);
        return new JournalFilterScope(this, timeZoneId, from, to);
    }

    public IReadOnlyDictionary<string, string> ToQuery()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Period != "all") values[PeriodKey] = Period;
        if (Period == "custom" && CustomFrom.HasValue) values[FromKey] = CustomFrom.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (Period == "custom" && CustomTo.HasValue) values[ToKey] = CustomTo.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (Side != "all") values[SideKey] = Side;
        if (HasInstrument) values[InstrumentKey] = Instrument;
        return values;
    }

    public string ToQueryString() => string.Join("&", ToQuery().Select(item => $"{item.Key}={Uri.EscapeDataString(item.Value)}"));
}

/// <summary>A filter kept under a name in one journal. Presets keep their name, so a saved "This month" follows the calendar.</summary>
public sealed record SavedJournalFilter(Guid Id, string Name, JournalFilter Filter);

/// <summary>A filter resolved against one journal's time zone and today's date.</summary>
public sealed class JournalFilterScope
{
    private readonly TimeZoneInfo _timeZone;

    public JournalFilterScope(JournalFilter filter, string? timeZoneId, DateOnly? from, DateOnly? to)
    {
        Filter = filter;
        _timeZone = TimeZoneCatalog.Resolve(timeZoneId);
        From = from;
        To = to;
        // Half-open UTC bounds: local midnight at the start of From, and local midnight after To.
        StartUtc = from.HasValue ? TimeZoneCatalog.FromLocal(from.Value.ToDateTime(TimeOnly.MinValue), timeZoneId).ToUniversalTime() : null;
        EndUtcExclusive = to.HasValue ? TimeZoneCatalog.FromLocal(to.Value.AddDays(1).ToDateTime(TimeOnly.MinValue), timeZoneId).ToUniversalTime() : null;
    }

    public JournalFilter Filter { get; }
    public DateOnly? From { get; }
    public DateOnly? To { get; }
    public DateTimeOffset? StartUtc { get; }
    public DateTimeOffset? EndUtcExclusive { get; }
    public bool IsActive => Filter.IsActive;
    public bool HasDateBounds => From.HasValue || To.HasValue;
    public string? Side => Filter.HasSide ? Filter.Side : null;
    public IReadOnlyList<string> Instruments => Filter.Instruments;

    public bool IncludesDate(DateOnly date) => (!From.HasValue || date >= From.Value) && (!To.HasValue || date <= To.Value);

    public bool Includes(Trade trade) => Filter.MatchesTrade(trade) && IncludesDate(JournalFilter.TradeDate(trade, _timeZone));

    public IReadOnlyList<Trade> Apply(IEnumerable<Trade> trades) => IsActive ? trades.Where(Includes).ToArray() : trades as IReadOnlyList<Trade> ?? trades.ToArray();

    /// <summary>Order events that happened while one of the included trades was open (with a minute either side for working orders).</summary>
    public IReadOnlyList<OrderEvent> ApplyToOrders(IEnumerable<OrderEvent> orders, IReadOnlyList<Trade> includedTrades)
        => ApplyToOrders(orders, includedTrades, order => order.Symbol, order => order.EventUtc);

    public IReadOnlyList<OrderLifecycleEvent> ApplyToOrders(IEnumerable<OrderLifecycleEvent> orders, IReadOnlyList<Trade> includedTrades)
        => ApplyToOrders(orders, includedTrades, order => order.Symbol, order => order.EventUtc);

    private IReadOnlyList<T> ApplyToOrders<T>(IEnumerable<T> orders, IReadOnlyList<Trade> includedTrades, Func<T, string> symbolOf, Func<T, DateTimeOffset> eventUtcOf)
    {
        if (!IsActive) return orders as IReadOnlyList<T> ?? orders.ToArray();
        // Merge each symbol's trade windows (plus one union over all windows for symbol-less
        // orders) so an order is one binary search instead of a scan over every trade.
        var windows = includedTrades
            .Select(trade => (Symbol: string.IsNullOrEmpty(trade.Symbol) ? string.Empty : trade.Symbol, Start: trade.EntryUtc.AddMinutes(-1), End: (trade.ExitUtc ?? DateTimeOffset.MaxValue.AddDays(-1)).AddMinutes(1)))
            .ToArray();
        var bySymbol = windows
            .GroupBy(window => window.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => MergeWindows(group.Select(window => (window.Start, window.End))), StringComparer.OrdinalIgnoreCase);
        var allWindows = MergeWindows(windows.Select(window => (window.Start, window.End)));
        return orders.Where(order =>
        {
            var eventUtc = eventUtcOf(order);
            var symbol = symbolOf(order);
            var candidates = string.IsNullOrEmpty(symbol)
                ? allWindows
                : bySymbol.GetValueOrDefault(symbol) ?? Array.Empty<(DateTimeOffset Start, DateTimeOffset End)>();
            return Contains(candidates, eventUtc);
        }).ToArray();
    }

    private static (DateTimeOffset Start, DateTimeOffset End)[] MergeWindows(IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> source)
    {
        var merged = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        foreach (var window in source.OrderBy(window => window.Start).ThenBy(window => window.End))
        {
            if (merged.Count > 0 && window.Start <= merged[^1].End)
            {
                if (window.End > merged[^1].End) merged[^1] = (merged[^1].Start, window.End);
            }
            else merged.Add(window);
        }
        return merged.ToArray();
    }

    private static bool Contains((DateTimeOffset Start, DateTimeOffset End)[] windows, DateTimeOffset eventUtc)
    {
        var low = 0;
        var high = windows.Length - 1;
        var candidate = -1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            if (windows[middle].Start <= eventUtc) { candidate = middle; low = middle + 1; }
            else high = middle - 1;
        }
        return candidate >= 0 && eventUtc <= windows[candidate].End;
    }

    public string PeriodLabel
    {
        get
        {
            if (!Filter.HasPeriod) return "All dates";
            var preset = JournalFilter.Periods.First(item => item.Value == Filter.Period).Label;
            var dates = RangeText(From, To);
            return Filter.Period == "custom" ? dates : $"{preset} · {dates}";
        }
    }

    public string SideLabel => Filter.SideLabel;
    public string InstrumentLabel => Filter.InstrumentLabel;
    public string TradeCriteriaLabel => Filter.TradeCriteriaLabel;

    public string Summary => Filter.HasInstrument ? $"{PeriodLabel} · {SideLabel} · {InstrumentLabel}" : $"{PeriodLabel} · {SideLabel}";

    public static string RangeText(DateOnly? from, DateOnly? to)
    {
        static string Full(DateOnly date) => date.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
        if (from.HasValue && to.HasValue)
        {
            if (from.Value == to.Value) return Full(from.Value);
            if (from.Value.Year != to.Value.Year) return $"{Full(from.Value)} – {Full(to.Value)}";
            if (from.Value.Month != to.Value.Month) return $"{from.Value.ToString("MMM d", CultureInfo.InvariantCulture)} – {Full(to.Value)}";
            return $"{from.Value.ToString("MMM d", CultureInfo.InvariantCulture)}–{to.Value.Day}, {to.Value.Year}";
        }
        if (from.HasValue) return $"From {Full(from.Value)}";
        if (to.HasValue) return $"Through {Full(to.Value)}";
        return "All dates";
    }
}
