using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Services;
using TradeFoundry.Services.Ai;

namespace TradeFoundry.Pages;

public sealed record NextDayBriefPanelViewModel(Guid JournalId, Journal Journal, DateOnly Target, int Lookback, bool Enabled, NextDayBriefPreview? Preview,
    SessionPlan Plan, DateOnly Today, IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, AiBriefFeedback>> Feedback, BriefTrackRecord? TrackRecord = null)
{
    public NextDayBriefRunViewModel RunModel(AiReviewRun run) =>
        new(JournalId, Journal, run, Plan, Feedback.GetValueOrDefault(run.Id) ?? new Dictionary<string, AiBriefFeedback>(), Today);

    public string BasePath => $"/journal/{JournalId:D}/next-day";
    public string DateText => Target.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

public sealed record NextDayBriefRunViewModel(Guid JournalId, Journal Journal, AiReviewRun Run, SessionPlan Plan, IReadOnlyDictionary<string, AiBriefFeedback> Feedback, DateOnly Today)
{
    public NextDayBriefManifest Manifest { get; } = NextDayBriefManifest.FromJson(Run.BundleManifestJson) ?? new NextDayBriefManifest { TargetDate = Run.ReviewDate };
    public NextDayBriefOutput? Output { get; } = Run.Status == AiReviewRunStatus.Completed ? NextDayBriefOutput.TryParse(Run.OutputText) : null;
    public NextDayBriefView? View => Output?.Normalize(Manifest);
    public string BasePath => $"/journal/{JournalId:D}/next-day";
    /// <summary>Watch-out outcomes can be marked once the session has started.</summary>
    public bool CanMarkOutcomes => Run.ReviewDate <= Today;
    public bool IsPlanSource => Plan.SourceRunId == Run.Id;

    public string? CitationUrl(BriefCitation citation) => citation.Kind switch
    {
        "trade" => $"/journal/{JournalId:D}/review?date={citation.Date:yyyy-MM-dd}&focus={Uri.EscapeDataString(citation.Id)}",
        "session" => $"/journal/{JournalId:D}/review?date={citation.Date:yyyy-MM-dd}",
        _ => null,
    };

    public AiBriefFeedback? FeedbackFor(string item) => Feedback.GetValueOrDefault(item);

    public string LocalCreated
    {
        get
        {
            try { return TimeZoneInfo.ConvertTime(Run.CreatedUtc, TimeZoneInfo.FindSystemTimeZoneById(Journal.TimeZone)).ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return Run.CreatedUtc.ToString("MMM d, HH:mm 'UTC'", CultureInfo.InvariantCulture); }
        }
    }
}

[Authorize]
public class NextDayBriefModel : PageModel
{
    private readonly TradeFoundryDb _database;
    private readonly NextDayBriefService _briefs;
    private readonly ILogger<NextDayBriefModel> _logger;

    public NextDayBriefModel(TradeFoundryDb database, NextDayBriefService briefs, ILogger<NextDayBriefModel> logger)
    {
        _database = database;
        _briefs = briefs;
        _logger = logger;
    }

    [BindProperty(SupportsGet = true)] public Guid JournalId { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? Date { get; set; }
    [BindProperty(SupportsGet = true)] public int? Lookback { get; set; }

    public NextDayBriefPanelViewModel Panel { get; private set; } = null!;
    public string? Flash { get; private set; }
    public string? FlashTone { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        var panel = await BuildPanelAsync(cancellationToken);
        if (panel is null) return NotFound();
        Panel = panel;
        Flash = TempData["NextDayBriefFlash"] as string;
        FlashTone = TempData["NextDayBriefFlashTone"] as string;
        return Page();
    }

    public async Task<IActionResult> OnGetPanelAsync(CancellationToken cancellationToken)
    {
        var panel = await BuildPanelAsync(cancellationToken);
        if (panel is null) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return Partial("_NextDayBriefPanel", panel);
    }

    public async Task<IActionResult> OnPostStartAsync(string? promptId, string? extraInstruction, int? lookback, CancellationToken cancellationToken)
    {
        if (_database.GetJournal(JournalId) is not { } journal) return NotFound();
        var target = Date ?? NextDayBriefDates.Default(DateTimeOffset.UtcNow, journal.TimeZone);
        try
        {
            var run = await _briefs.StartAsync(JournalId, target, new NextDayBriefStartRequest(promptId, extraInstruction, lookback ?? Lookback), cancellationToken);
            return new JsonResult(new { runId = run.Id });
        }
        catch (AiProviderException ex)
        {
            return new JsonResult(new { error = ex.Message, code = ex.Code, usageLimit = ex.IsUsageLimit }) { StatusCode = StatusCodes.Status400BadRequest };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogError(ex, "Next-day brief for {Date} could not start.", target);
            return new JsonResult(new { error = $"The brief could not start: {ex.Message}", code = "unexpected" }) { StatusCode = StatusCodes.Status500InternalServerError };
        }
    }

    public IActionResult OnGetProgress(Guid runId)
    {
        Response.Headers.CacheControl = "no-store";
        var progress = _briefs.GetProgress(JournalId, runId);
        return progress is null ? NotFound() : new JsonResult(new
        {
            status = progress.Status,
            characters = progress.CharactersReceived,
            elapsedSeconds = Math.Round(progress.ElapsedSeconds, 1),
            error = progress.ErrorMessage,
        });
    }

    public IActionResult OnPostCancel(Guid runId) =>
        _briefs.Cancel(JournalId, runId) ? new JsonResult(new { cancelled = true }) : NotFound();

    public IActionResult OnGetRun(Guid runId)
    {
        var journal = _database.GetJournal(JournalId);
        var run = journal is null ? null : _briefs.GetRun(JournalId, runId);
        if (run is null) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return Partial("_NextDayBriefRun", RunViewModel(journal!, run));
    }

    public IActionResult OnPostDelete(Guid runId) =>
        _briefs.DeleteRun(JournalId, runId) ? new JsonResult(new { deleted = true }) : NotFound();

    public IActionResult OnPostFeedback(Guid runId, string? item, string? useful, string? outcome)
    {
        if (string.IsNullOrWhiteSpace(item)) return BadRequest();
        bool? usefulValue = useful switch { "1" or "true" => true, "0" or "false" => false, _ => null };
        var outcomeValue = string.IsNullOrWhiteSpace(outcome) ? null : outcome;
        try
        {
            return _database.SetAiBriefFeedback(JournalId, runId, item, usefulValue, outcomeValue)
                ? new JsonResult(new { saved = true, useful = usefulValue, outcome = outcomeValue })
                : NotFound();
        }
        catch (ArgumentException ex)
        {
            return new JsonResult(new { error = ex.Message }) { StatusCode = StatusCodes.Status400BadRequest };
        }
    }

    /// <summary>Saves the session's plan (from a brief or written by hand), then returns to <paramref name="returnUrl"/>.</summary>
    public IActionResult OnPostSavePlan(int revision, Guid? sourceRunId, string? focus, List<string>? ruleIf, List<string>? ruleThen,
        string? maxLoss, string? maxTrades, string? stopTime, string? experiment, string? successMeasure, string? returnUrl)
    {
        if (_database.GetJournal(JournalId) is null || Date is not { } date) return NotFound();
        try
        {
            var ifs = ruleIf ?? [];
            var thens = ruleThen ?? [];
            var rules = Enumerable.Range(0, Math.Max(ifs.Count, thens.Count))
                .Select(index => new SessionPlanRule(ifs.ElementAtOrDefault(index) ?? string.Empty, thens.ElementAtOrDefault(index) ?? string.Empty))
                .ToArray();
            var draft = new SessionPlanDraft(focus, rules, ParseDecimal(maxLoss, "max loss"), ParseInt(maxTrades, "max trades"), ParseTime(stopTime),
                experiment, successMeasure, sourceRunId);
            var result = _database.SaveSessionPlan(JournalId, date, draft, revision, sourceRunId is null ? "saved" : "accepted from brief");
            return RedirectWithFlash(returnUrl, date, result.Conflict ? "The plan changed in another tab. Reload and try again." : $"Plan saved for {date:dddd, MMM d}.", result.Conflict ? "warning" : "success");
        }
        catch (InvalidOperationException ex)
        {
            return RedirectWithFlash(returnUrl, date, ex.Message, "error");
        }
    }

    public IActionResult OnPostPlanResult(int revision, string? result, string? note, string? returnUrl)
    {
        if (_database.GetJournal(JournalId) is null || Date is not { } date) return NotFound();
        try
        {
            var saved = _database.SaveSessionExperimentResult(JournalId, date, string.IsNullOrWhiteSpace(result) ? null : result, note, revision);
            return RedirectWithFlash(returnUrl, date, saved.Conflict ? "The plan changed in another tab. Reload and try again." : "Experiment result saved.", saved.Conflict ? "warning" : "success");
        }
        catch (InvalidOperationException ex)
        {
            return RedirectWithFlash(returnUrl, date, ex.Message, "error");
        }
    }

    /// <summary>Flashes on the page the redirect goes to: the Review page's plan card or this page.</summary>
    private IActionResult RedirectWithFlash(string? returnUrl, DateOnly date, string message, string tone)
    {
        var target = SafeReturn(returnUrl, date);
        var prefix = target.Contains("/review", StringComparison.OrdinalIgnoreCase) ? "SessionPlan" : "NextDayBrief";
        TempData[$"{prefix}Flash"] = message;
        TempData[$"{prefix}FlashTone"] = tone;
        return LocalRedirect(target);
    }

    private string SafeReturn(string? returnUrl, DateOnly date) =>
        !string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl) ? returnUrl : $"/journal/{JournalId:D}/next-day?date={date:yyyy-MM-dd}";

    private static decimal? ParseDecimal(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return decimal.TryParse(value.Trim().TrimStart('$'), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : throw new InvalidOperationException($"Enter the {name} as a number.");
    }

    private static int? ParseInt(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : throw new InvalidOperationException($"Enter the {name} as a whole number.");
    }

    private static TimeOnly? ParseTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return TimeOnly.TryParseExact(value.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed : throw new InvalidOperationException("Enter the stop time as HH:mm, for example 10:30.");
    }

    internal NextDayBriefRunViewModel RunViewModel(Journal journal, AiReviewRun run) =>
        new(JournalId, journal, run, _database.GetSessionPlan(JournalId, run.ReviewDate), _database.GetAiBriefFeedback(JournalId, run.Id), Today(journal));

    private static DateOnly Today(Journal journal) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneCatalog.Resolve(journal.TimeZone)).DateTime);

    private async Task<NextDayBriefPanelViewModel?> BuildPanelAsync(CancellationToken cancellationToken)
    {
        var journal = _database.GetJournal(JournalId);
        if (journal is null) return null;
        var target = Date ?? NextDayBriefDates.Default(DateTimeOffset.UtcNow, journal.TimeZone);
        var lookback = NextDayBriefStatistics.ClampLookback(Lookback ?? NextDayBriefSettings.Load(_database, JournalId).Lookback);
        var preview = _briefs.Enabled ? await _briefs.PreviewAsync(JournalId, target, lookback, cancellationToken) : null;
        var feedback = (preview?.Runs ?? []).ToDictionary(run => run.Id, run => _database.GetAiBriefFeedback(JournalId, run.Id));
        return new NextDayBriefPanelViewModel(JournalId, journal, target, lookback, _briefs.Enabled, preview, _database.GetSessionPlan(JournalId, target), Today(journal), feedback,
            _briefs.Enabled ? _briefs.TrackRecord(JournalId) : null);
    }
}
