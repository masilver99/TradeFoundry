using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Services.Backup;

namespace TradeFoundry.Services.Ai;

/// <summary>
/// Writes the next session's brief for journals that turned on automatic briefs. After the configured local time it briefs
/// the next weekday. A brief whose evidence hasn't changed since the last one is skipped, so a late import causes a fresh
/// brief and an idle evening causes none. Missed evenings (computer off or asleep) catch up until 09:30 on the session day.
/// </summary>
public sealed class NextDayBriefScheduler : BackgroundService
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(60);
    internal static readonly TimeOnly CatchUpUntil = new(9, 30);

    private readonly TradeFoundryDb _database;
    private readonly NextDayBriefService _briefs;
    private readonly IAiReviewProvider _provider;
    private readonly NextDayBriefNotices _notices;
    private readonly AppActivityGate? _gate;
    private readonly TimeProvider _time;
    private readonly AiOptions _options;
    private readonly ILogger<NextDayBriefScheduler> _logger;
    private readonly HashSet<string> _attempted = new(StringComparer.Ordinal);

    public NextDayBriefScheduler(TradeFoundryDb database, NextDayBriefService briefs, IAiReviewProvider provider, NextDayBriefNotices notices,
        TimeProvider time, IOptions<AiOptions> options, ILogger<NextDayBriefScheduler> logger, AppActivityGate? gate = null)
    {
        _database = database;
        _briefs = briefs;
        _provider = provider;
        _notices = notices;
        _gate = gate;
        _time = time;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The next-day brief schedule check failed.");
            }

            try
            {
                await Task.Delay(CheckInterval, _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One check. Returns the runs it started.</summary>
    internal async Task<IReadOnlyList<AiReviewRun>> CheckAsync(CancellationToken cancellationToken)
    {
        var started = new List<AiReviewRun>();
        if (!_options.Enabled || _gate?.InMaintenance == true) return started;
        var now = _time.GetUtcNow();
        foreach (var journal in _database.GetJournals())
        {
            var settings = NextDayBriefSettings.Load(_database, journal.Id);
            if (!settings.Auto || DueTarget(now, journal.TimeZone, settings, journal.Id) is not { } target) continue;
            if (_briefs.IsRunning(journal.Id, target)) continue;

            var connection = _provider.GetStatus();
            if (!connection.CanRun)
            {
                if (!_notices.HasProblem(journal.Id, target))
                    _notices.Problem(journal.Id, target, $"Couldn't write the brief for {target:dddd}: {connection.Problem ?? "connect ChatGPT in Settings → AI review."}");
                continue;
            }

            var hash = _briefs.CurrentHash(journal.Id, target, settings.Lookback);
            if (hash is null) continue;
            var attemptKey = $"{journal.Id:D}:{target:yyyy-MM-dd}:{hash}";
            if (_attempted.Contains(attemptKey)) continue;
            if (_briefs.LatestCompleted(journal.Id, target) is { } latest && latest.BundleHash == hash)
            {
                _attempted.Add(attemptKey);
                continue;
            }

            _attempted.Add(attemptKey);
            try
            {
                started.Add(await _briefs.StartAsync(journal.Id, target, new NextDayBriefStartRequest(null, null, settings.Lookback, Scheduled: true), cancellationToken));
            }
            catch (AiProviderException ex) when (ex.Code is "busy" or "already_running")
            {
                _attempted.Remove(attemptKey);
            }
            catch (AiProviderException ex)
            {
                _logger.LogInformation("Scheduled brief for {Target} not written: {Reason}", target, ex.Message);
                _notices.Problem(journal.Id, target, $"Couldn't write the brief for {target:dddd}: {ex.Message}");
            }
        }
        return started;
    }

    /// <summary>The session a brief is due for now, or null. After the configured time it's the next weekday; before 09:30 on a
    /// weekday with no brief yet, it's today (catch-up after the computer was off).</summary>
    internal DateOnly? DueTarget(DateTimeOffset nowUtc, string timeZoneId, NextDayBriefSettings settings, Guid journalId)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, TimeZoneCatalog.Resolve(timeZoneId)).DateTime;
        var today = DateOnly.FromDateTime(local);
        var time = TimeOnly.FromDateTime(local);
        if (time >= settings.ParsedTime) return NextDayBriefDates.After(today);
        if (today.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && time < CatchUpUntil && _briefs.LatestCompleted(journalId, today) is null)
            return today;
        return null;
    }
}
