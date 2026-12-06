using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TradeFoundry.Core;
using TradeFoundry.Data;

namespace TradeFoundry.Services.Ai;

public sealed record NextDayBriefStartRequest(string? PromptId, string? ExtraInstruction, int? Lookback, bool Scheduled = false);

public sealed record NextDayBriefPreview(
    NextDayBriefManifest Manifest,
    AiConnectionStatus Connection,
    AiModel? Model,
    string? ReasoningEffort,
    IReadOnlyList<AiReviewPrompt> Prompts,
    string DefaultPromptId,
    IReadOnlyList<AiReviewRun> Runs,
    Guid? ActiveRunId,
    string? Problem);

/// <summary>Picks which session a brief is for. There is no exchange holiday calendar; the page lets the trader choose another date.</summary>
public static class NextDayBriefDates
{
    /// <summary>Local time after which "today" is over and the brief looks to the next session.</summary>
    public static readonly TimeOnly SessionEnd = new(16, 0);

    /// <summary>The next Monday to Friday after <paramref name="date"/>.</summary>
    public static DateOnly After(DateOnly date)
    {
        var next = date.AddDays(1);
        while (next.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) next = next.AddDays(1);
        return next;
    }

    /// <summary>Today when it's a weekday before the session ends in the journal's time zone; otherwise the next weekday.</summary>
    public static DateOnly Default(DateTimeOffset nowUtc, string? timeZoneId)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, TimeZoneCatalog.Resolve(timeZoneId)).DateTime;
        var today = DateOnly.FromDateTime(local);
        return today.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && TimeOnly.FromDateTime(local) < SessionEnd ? today : After(today);
    }
}

/// <summary>Per-journal settings for briefs written on a schedule. Stored as an app setting.</summary>
public sealed record NextDayBriefSettings
{
    public bool Auto { get; init; }
    /// <summary>Local time, <c>HH:mm</c>, at or after which the next session's brief is written.</summary>
    public string Time { get; init; } = "17:30";
    public int Lookback { get; init; } = NextDayBriefStatistics.DefaultLookbackSessions;

    public TimeOnly ParsedTime => TimeOnly.TryParseExact(Time, "HH:mm", out var value) ? value : new TimeOnly(17, 30);

    public static string Key(Guid journalId) => $"next_day_brief:{journalId:D}";

    public static NextDayBriefSettings Load(TradeFoundryDb database, Guid journalId)
    {
        var json = database.GetAppSetting(Key(journalId));
        if (string.IsNullOrWhiteSpace(json)) return new NextDayBriefSettings();
        try { return JsonSerializer.Deserialize<NextDayBriefSettings>(json, JsonOptions) ?? new NextDayBriefSettings(); }
        catch (JsonException) { return new NextDayBriefSettings(); }
    }

    public static void Save(TradeFoundryDb database, Guid journalId, NextDayBriefSettings settings)
    {
        if (!TimeOnly.TryParseExact(settings.Time, "HH:mm", out _)) throw new InvalidOperationException("Enter the time as HH:mm, for example 17:30.");
        var clean = settings with { Lookback = NextDayBriefStatistics.ClampLookback(settings.Lookback) };
        database.SetAppSetting(Key(journalId), JsonSerializer.Serialize(clean, JsonOptions));
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}

/// <summary>Briefs that finished and haven't been superseded, newest per journal, for the notifications panel.</summary>
public sealed class NextDayBriefNotices
{
    private readonly ConcurrentDictionary<Guid, NextDayBriefNotice> _ready = new();
    private readonly ConcurrentDictionary<string, NextDayBriefNotice> _problems = new();

    public void Ready(AiReviewRun run) => _ready[run.JournalId] = new NextDayBriefNotice(run.Id.ToString("D"), run.JournalId, run.ReviewDate, "info",
        $"Your brief for {run.ReviewDate:dddd, MMM d} is ready.");

    public void Problem(Guid journalId, DateOnly target, string message)
    {
        var key = $"{journalId:D}:{target:yyyy-MM-dd}";
        _problems[key] = new NextDayBriefNotice($"problem:{key}", journalId, target, "warning", message);
    }

    public bool HasProblem(Guid journalId, DateOnly target) => _problems.ContainsKey($"{journalId:D}:{target:yyyy-MM-dd}");

    public IReadOnlyList<NextDayBriefNotice> For(Guid journalId) =>
        [.. _ready.Values.Where(n => n.JournalId == journalId), .. _problems.Values.Where(n => n.JournalId == journalId)];
}

/// <summary>How the trader has rated recent briefs: watch-outs that happened, and items marked useful or not.</summary>
public sealed record BriefTrackRecord(int Briefs, int WatchOuts, int Happened, int DidNot, int NotApplicable, int Useful, int NotUseful)
{
    public int Unmarked => Math.Max(0, WatchOuts - Happened - DidNot - NotApplicable);
    public bool HasData => Briefs > 0;
}

public sealed record NextDayBriefNotice(string Key, Guid JournalId, DateOnly Target, string Severity, string Message);

/// <summary>Writes next-day briefs and records each one immutably in <c>ai_review_runs</c> with scope <c>next_day</c>.</summary>
public sealed class NextDayBriefService
{
    public const int MaxExtraInstructionLength = AiReviewService.MaxExtraInstructionLength;

    private readonly TradeFoundryDb _database;
    private readonly NextDayBriefBundleBuilder _bundles;
    private readonly IAiReviewProvider _provider;
    private readonly AiPromptLibrary _prompts;
    private readonly AiOptions _options;
    private readonly AiRunRunner _runner;
    private readonly NextDayBriefNotices? _notices;

    public NextDayBriefService(TradeFoundryDb database, NextDayBriefBundleBuilder bundles, IAiReviewProvider provider, AiPromptLibrary prompts,
        IOptions<AiOptions> options, AiRunRunner runner, NextDayBriefNotices? notices = null)
    {
        _database = database;
        _bundles = bundles;
        _provider = provider;
        _prompts = prompts;
        _options = options.Value;
        _runner = runner;
        _notices = notices;
        if (_notices is not null)
            _runner.Finished += run =>
            {
                if (run.Scope == AiRunScopes.NextDay && _database.GetAiReviewRun(run.JournalId, run.Id) is { Status: AiReviewRunStatus.Completed } finished)
                    _notices.Ready(finished);
            };
    }

    public bool Enabled => _options.Enabled;

    public NextDayBriefBundle Describe(Guid journalId, DateOnly target, int? lookback) => _bundles.Describe(journalId, target, lookback);

    public async Task<NextDayBriefPreview> PreviewAsync(Guid journalId, DateOnly target, int? lookback, CancellationToken cancellationToken)
    {
        var connection = _provider.GetStatus();
        var manifest = _bundles.Describe(journalId, target, lookback).Manifest;
        AiModel? model = null;
        var problem = connection.Problem;
        if (connection.CanRun)
        {
            try { model = await AiModelResolver.ResolveAsync(_provider, connection, cancellationToken); }
            catch (AiProviderException ex) { problem = ex.Message; }
        }
        return new NextDayBriefPreview(manifest, connection, model, model is null ? null : AiModelResolver.EffectiveEffort(connection, model),
            _prompts.List(AiRunScopes.NextDay), _prompts.GetDefault(AiRunScopes.NextDay).Id, _database.GetAiReviewRuns(journalId, AiRunScopes.NextDay, target),
            _runner.ActiveRunId(journalId, AiRunScopes.NextDay, target), problem);
    }

    public async Task<AiReviewRun> StartAsync(Guid journalId, DateOnly target, NextDayBriefStartRequest request, CancellationToken cancellationToken)
    {
        if (!_options.Enabled) throw new AiProviderException("disabled", "AI is turned off.");
        _runner.EnsureCanStart(journalId, AiRunScopes.NextDay, target, "A brief for this session is already being written.");
        var extra = (request.ExtraInstruction ?? string.Empty).Trim();
        if (extra.Length > MaxExtraInstructionLength)
            throw new AiProviderException("instruction_too_long", $"Keep the extra instruction under {MaxExtraInstructionLength} characters.");
        var prompt = _prompts.Find(request.PromptId, AiRunScopes.NextDay) ?? _prompts.GetDefault(AiRunScopes.NextDay);

        var connection = _provider.GetStatus();
        if (!connection.CanRun) throw new AiProviderException("not_connected", connection.Problem ?? "Connect an AI provider in Settings → AI review first.");
        var model = await AiModelResolver.ResolveAsync(_provider, connection, cancellationToken)
            ?? throw new AiProviderException("no_models", "No models are available for this connection.");
        var effort = AiModelResolver.EffectiveEffort(connection, model);

        var journal = _database.GetJournal(journalId) ?? throw new AiProviderException("not_found", "Journal was not found.");
        var bundle = _bundles.Describe(journalId, target, request.Lookback);
        if (!bundle.Manifest.HasContent) throw new AiProviderException("empty_history", "There are no completed sessions before this date to brief from.");

        var instructions = Instructions(prompt, extra, journal, bundle.Manifest);
        var (aiRequest, hash) = NextDayBriefBundleBuilder.BuildRequest(bundle, model.Slug, effort, instructions);
        var run = new AiReviewRun
        {
            Id = Guid.NewGuid(),
            JournalId = journalId,
            Scope = AiRunScopes.NextDay,
            ReviewDate = target,
            PromptId = prompt.Id,
            PromptName = prompt.Name,
            PromptSnapshot = instructions,
            ExtraInstruction = request.Scheduled ? "(scheduled)" : extra,
            Provider = _provider.Id,
            Model = model.Slug,
            ReasoningEffort = effort,
            BundleHash = hash,
            BundleManifestJson = bundle.Manifest.ToJson(),
            Status = AiReviewRunStatus.Running,
            CreatedUtc = DateTimeOffset.UtcNow,
        };
        _runner.Start(run, aiRequest, TimeSpan.FromMinutes(Math.Max(2, _options.RequestTimeoutMinutes + 1)), text => NextDayBriefOutput.TryParse(text) is not null);
        return run;
    }

    /// <summary>The hash a brief would have now with the default prompt, for skipping scheduled runs when nothing changed.</summary>
    public string? CurrentHash(Guid journalId, DateOnly target, int? lookback)
    {
        var journal = _database.GetJournal(journalId);
        if (journal is null) return null;
        var bundle = _bundles.Describe(journalId, target, lookback);
        if (!bundle.Manifest.HasContent) return null;
        var instructions = Instructions(_prompts.GetDefault(AiRunScopes.NextDay), string.Empty, journal, bundle.Manifest);
        return NextDayBriefBundleBuilder.EvidenceHash(bundle.EvidenceText, instructions);
    }

    public bool IsRunning(Guid journalId, DateOnly target) => _runner.IsRunning(journalId, AiRunScopes.NextDay, target);

    public AiReviewProgress? GetProgress(Guid journalId, Guid runId) => _runner.GetProgress(journalId, runId, AiRunScopes.NextDay);

    public bool Cancel(Guid journalId, Guid runId) => _runner.Cancel(journalId, runId, AiRunScopes.NextDay);

    public AiReviewRun? GetRun(Guid journalId, Guid runId) =>
        _database.GetAiReviewRun(journalId, runId) is { Scope: AiRunScopes.NextDay } run ? run : null;

    public bool DeleteRun(Guid journalId, Guid runId) => GetRun(journalId, runId) is not null && _database.DeleteAiReviewRun(journalId, runId);

    /// <summary>The newest completed brief for a session, if any.</summary>
    public AiReviewRun? LatestCompleted(Guid journalId, DateOnly target) =>
        _database.GetAiReviewRuns(journalId, AiRunScopes.NextDay, target).FirstOrDefault(run => run.Status == AiReviewRunStatus.Completed);

    internal Task WaitForRunAsync(Guid runId) => _runner.WaitForRunAsync(runId);

    /// <summary>The trader's verdicts on the last <paramref name="limit"/> completed briefs (newest brief per session).</summary>
    public BriefTrackRecord TrackRecord(Guid journalId, int limit = 30)
    {
        var briefs = _database.GetRecentCompletedAiReviewRuns(journalId, AiRunScopes.NextDay, limit * 3)
            .GroupBy(run => run.ReviewDate).Select(group => group.First()).Take(limit).ToArray();
        var watchOuts = 0;
        int happened = 0, didNot = 0, notApplicable = 0, useful = 0, notUseful = 0;
        foreach (var brief in briefs)
        {
            watchOuts += Math.Min(NextDayBriefOutput.MaxShortList, NextDayBriefOutput.TryParse(brief.OutputText)?.WatchOuts?.Count ?? 0);
            foreach (var feedback in _database.GetAiBriefFeedback(journalId, brief.Id).Values)
            {
                if (feedback.Useful == true) useful++;
                if (feedback.Useful == false) notUseful++;
                if (!feedback.Item.StartsWith("watch_outs/", StringComparison.Ordinal)) continue;
                if (feedback.Outcome == BriefItemOutcomes.Happened) happened++;
                else if (feedback.Outcome == BriefItemOutcomes.DidNot) didNot++;
                else if (feedback.Outcome == BriefItemOutcomes.NotApplicable) notApplicable++;
            }
        }
        return new BriefTrackRecord(briefs.Length, watchOuts, happened, didNot, notApplicable, useful, notUseful);
    }

    private static string Instructions(AiReviewPrompt prompt, string extra, Journal journal, NextDayBriefManifest manifest) =>
        NextDayBriefPrompts.BuildInstructions(prompt, extra,
            new AiPromptContext(manifest.TargetDate, journal.Name, journal.Currency, journal.TimeZone, manifest.TradeCount, manifest.LookbackSessions, manifest.LastSession));
}
