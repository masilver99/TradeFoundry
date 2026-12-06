using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.DependencyInjection;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Services;

namespace TradeFoundry.Pages;

[Authorize]
public class ReviewModel : PageModel
{
    private readonly TradeReviewService _reviews;
    private readonly TradeFoundryDb _database;
    private readonly TradingSetupService? _setups;
    private readonly MarketProbabilityService? _market;

    public ReviewModel(TradeReviewService reviews, TradeFoundryDb database)
        : this(reviews, database, null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public ReviewModel(TradeReviewService reviews, TradeFoundryDb database, TradingSetupService? setups, MarketProbabilityService? market = null)
    {
        _reviews = reviews;
        _database = database;
        _setups = setups;
        _market = market;
    }

    [BindProperty(SupportsGet = true)] public Guid JournalId { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? Date { get; set; }
    [BindProperty(SupportsGet = true)] public string? Focus { get; set; }
    [BindProperty(SupportsGet = true)] public string? Section { get; set; } = "details";
    [BindProperty(SupportsGet = true)] public string? Interval { get; set; }
    [BindProperty(SupportsGet = true)] public bool Saved { get; set; }
    [BindProperty(SupportsGet = true)] public bool JournalSaved { get; set; }
    [BindProperty(SupportsGet = true)] public bool RatingSaved { get; set; }
    [BindProperty(SupportsGet = true)] public bool RatingCleared { get; set; }
    /// <summary>Values to show in the day rating dialog after a failed save, so the user's input is not lost.</summary>
    public int? PendingRating { get; private set; }
    public string? PendingRatingDescription { get; private set; }
    public bool ReopenRatingDialog { get; private set; }
    public bool HasPendingRatingInput { get; private set; }
    /// <summary>Show trades the journal filter's direction would hide on this day.</summary>
    [BindProperty(SupportsGet = true, Name = "showHidden")] public bool ShowHidden { get; set; }
    [BindProperty] public TradeReviewPatch Edit { get; set; } = new();
    [BindProperty] public string? DailyJournalStateJson { get; set; }
    [BindProperty] public IFormFile? Screenshot { get; set; }
    [BindProperty] public string? AttachmentCaption { get; set; }
    [BindProperty] public List<TradeSetupCriterionEvaluationInput> SetupCriterionEvaluations { get; set; } = new();

    public DailyReviewModel Day { get; private set; } = new();
    /// <summary>The day statistics panel; null when the day has no completed trade.</summary>
    public DayStatsViewModel? DayStats { get; private set; }
    /// <summary>Each completed trade's report card by review key.</summary>
    public IReadOnlyDictionary<string, TradeReportCard> ReportCards { get; private set; } = new Dictionary<string, TradeReportCard>();
    public MaeTargetSettings MaeTargets { get; private set; } = new();
    public string? ErrorMessage { get; private set; }
    public string? NoticeMessage { get; private set; }
    /// <summary>The session plan card; null when the plan can't be loaded.</summary>
    public SessionPlanCardViewModel? SessionPlanCard { get; private set; }
    public DailyReviewTrade[] DayTrades => Day.CompletedTrades.Concat(Day.OpenTrades).ToArray();
    public DailyReviewTrade? ActiveTrade => DayTrades.FirstOrDefault(item => item.Trade.ReviewKey == Focus) ?? DayTrades.FirstOrDefault();

    public MaeTradeMetrics MaeReview(Trade trade, TradeReviewAnnotation? annotation = null)
        => MaeReviewMetrics.Build(trade, MaeTargets, annotation?.PlannedRiskCurrency, annotation?.PlannedRiskPoints);

    public IActionResult OnGet()
    {
        try
        {
            var date = Date ?? _reviews.GetDefaultDate(JournalId, FilterScope);
            Day = GetFilteredDay(date);
            MaeTargets = _database.GetMaeTargetSettings(JournalId);
            Date = date;
            DailyJournalStateJson = Day.DailyJournal.Text;
            Focus = ActiveTrade?.Trade.ReviewKey;
            BuildDayInsights();
            BuildSessionPlanCard(date);
        }
        catch (InvalidOperationException)
        {
            return NotFound();
        }

        if (RatingCleared) NoticeMessage = "Day rating cleared.";
        else if (RatingSaved) NoticeMessage = "Day rating saved.";
        else if (JournalSaved) NoticeMessage = "Daily journal saved.";
        else if (Saved) NoticeMessage = "Review saved.";
        return Page();
    }

    public IActionResult OnGetCandleChart(Guid journalId, string reviewKey, string? interval)
    {
        var trade = _database.GetTradeByReviewKey(journalId, reviewKey);
        if (trade is null)
            return NotFound();

        var journal = _database.GetJournal(trade.JournalId);
        if (journal is null)
            return NotFound();

        var query = GetTradeBarQuery(trade, interval);
        return new JsonResult(new
        {
            requestedInterval = query.RequestedInterval,
            resolvedInterval = query.ResolvedInterval,
            sourceTimeframe = trade.SourceTimeframe,
            timeZone = TimeZoneCatalog.CanonicalId(journal.TimeZone),
            barCount = query.Bars.Count,
            availabilityNote = query.AvailabilityNote,
            usedDefaultBarInterval = string.IsNullOrWhiteSpace(interval) && string.IsNullOrWhiteSpace(trade.SourceTimeframe),
            availableIntervals = BuildAvailableBarIntervals(query.AvailableSeries),
            payload = query.Bars.Count == 0 ? null : ChartRenderer.CandlePayload(trade, query, journal.TimeZone)
        });
    }

    public IActionResult OnGetCandleBars(Guid journalId, string reviewKey, string? interval, string? direction, string? cursor, int limit = 300)
    {
        var trade = _database.GetTradeByReviewKey(journalId, reviewKey);
        if (trade is null)
            return NotFound();

        if (!string.Equals(direction, "before", StringComparison.OrdinalIgnoreCase) && !string.Equals(direction, "after", StringComparison.OrdinalIgnoreCase))
            return BadRequest("direction must be before or after.");
        if (string.IsNullOrWhiteSpace(cursor) || !DateTimeOffset.TryParse(cursor, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cursorUtc) || cursorUtc.Offset != TimeSpan.Zero)
            return BadRequest("cursor must be a valid UTC timestamp.");
        if (limit is < 1 or > 500)
            return BadRequest("limit must be between 1 and 500.");
        if (!BarIntervals.TryNormalize(interval, out var normalizedInterval, allowSource: true))
            return BadRequest("interval must be source or a positive minute-based interval.");

        try
        {
            var page = _database.GetBarHistoryPage(trade.JournalId, trade.Symbol, normalizedInterval, cursorUtc.ToUniversalTime(), string.Equals(direction, "before", StringComparison.OrdinalIgnoreCase), limit);
            return new JsonResult(new
            {
                bars = page.Bars.Select(bar => new
                {
                    time = bar.EventUtc.ToUnixTimeSeconds(),
                    open = bar.Open,
                    high = bar.High,
                    low = bar.Low,
                    close = bar.Close,
                    volume = bar.Volume
                }),
                hasMore = page.HasMore,
                interval = page.ResolvedInterval,
                direction = direction!.ToLowerInvariant()
            });
        }
        catch (FormatException exception)
        {
            return BadRequest(exception.Message);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            return BadRequest(exception.Message);
        }
    }

    public IActionResult OnPostSaveDailyRating(int? rating, string? ratingDescription, int expectedRevision, DateOnly date, bool clear = false)
    {
        Date = date;
        try
        {
            var result = clear
                ? _reviews.SaveDailyRating(JournalId, date, null, null, expectedRevision)
                : _reviews.SaveDailyRating(JournalId, date, rating, ratingDescription, expectedRevision);
            if (result.Conflict)
            {
                return RatingError(rating, ratingDescription, "This day's rating changed in another window. The latest saved rating is shown; review it before saving again.", keepInput: false);
            }

            return RedirectToPage(new
            {
                journalId = JournalId,
                date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ratingSaved = clear ? (bool?)null : true,
                ratingCleared = clear ? true : (bool?)null
            });
        }
        catch (ArgumentException exception)
        {
            return RatingError(rating, ratingDescription, exception.Message, keepInput: true);
        }
        catch (InvalidOperationException exception)
        {
            return RatingError(rating, ratingDescription, exception.Message, keepInput: true);
        }
    }

    private IActionResult RatingError(int? rating, string? description, string message, bool keepInput)
    {
        LoadDay();
        DailyJournalStateJson = Day.DailyJournal.Text;
        Focus = ActiveTrade?.Trade.ReviewKey;
        if (keepInput)
        {
            PendingRating = rating;
            PendingRatingDescription = description;
            HasPendingRatingInput = true;
        }
        ReopenRatingDialog = true;
        ErrorMessage = message;
        ModelState.AddModelError(string.Empty, message);
        return Page();
    }

    public IActionResult OnPostSaveDailyJournal(string dailyJournalStateJson, int expectedRevision, DateOnly date)
    {
        Date = date;
        try
        {
            var result = _reviews.SaveDailyJournal(JournalId, date, dailyJournalStateJson, expectedRevision);
            if (result.Conflict)
            {
                LoadDay();
                DailyJournalStateJson = result.Entry.Text;
                ErrorMessage = "This daily journal changed in another window. Reload the current values before saving again.";
                ModelState.AddModelError(string.Empty, ErrorMessage);
                return Page();
            }

            return RedirectToPage(new
            {
                journalId = JournalId,
                date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                journalSaved = true
            });
        }
        catch (ArgumentException exception)
        {
            LoadDay();
            DailyJournalStateJson = dailyJournalStateJson;
            ErrorMessage = exception.Message;
            ModelState.AddModelError(string.Empty, ErrorMessage);
            return Page();
        }
        catch (InvalidOperationException exception)
        {
            LoadDay();
            DailyJournalStateJson = dailyJournalStateJson;
            ErrorMessage = exception.Message;
            ModelState.AddModelError(string.Empty, ErrorMessage);
            return Page();
        }
    }

    public async Task<IActionResult> OnPostSaveAsync(string reviewKey, int expectedRevision, DateOnly date, bool saveAndNext = false, CancellationToken cancellationToken = default)
    {
        Date = date;
        Edit.ExpectedRevision = expectedRevision;
        try
        {
            var result = _reviews.Save(JournalId, reviewKey, Edit);
            if (result.Conflict)
            {
                LoadDay();
                ErrorMessage = "This review changed in another window. Reload the current values before saving again.";
                ModelState.AddModelError(string.Empty, ErrorMessage);
                return Page();
            }

            if (Screenshot is { Length: > 0 })
            {
                try
                {
                    await using var content = Screenshot.OpenReadStream();
                    await _reviews.SaveAttachmentAsync(JournalId, reviewKey, content, Screenshot.FileName, Screenshot.ContentType, Screenshot.Length, cancellationToken: cancellationToken);
                }
                catch (InvalidOperationException exception)
                {
                    NoticeMessage = $"Review saved, but the screenshot was not attached: {exception.Message}";
                }
            }

            if (!saveAndNext)
                return RedirectToPage(new { journalId = JournalId, date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), focus = reviewKey, section = "review", saved = true });

            var next = NextTradeKey(GetFilteredDay(date, reviewKey), reviewKey);
            if (next is not null)
                return RedirectToPage(new { journalId = JournalId, date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), focus = next, section = "review", saved = true });

            var currentDay = GetFilteredDay(date);
            if (currentDay.NextDate.HasValue)
            {
                var nextDay = GetFilteredDay(currentDay.NextDate.Value);
                return RedirectToPage(new { journalId = JournalId, date = currentDay.NextDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), focus = FirstTradeKey(nextDay), section = "review", saved = true });
            }

            return RedirectToPage(new { journalId = JournalId, date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), section = "review", saved = true });
        }
        catch (ArgumentException exception)
        {
            LoadDay();
            ErrorMessage = exception.Message;
            ModelState.AddModelError(string.Empty, ErrorMessage);
            return Page();
        }
        catch (InvalidOperationException exception)
        {
            LoadDay();
            ErrorMessage = exception.Message;
            ModelState.AddModelError(string.Empty, ErrorMessage);
            return Page();
        }
    }

    public IActionResult OnPostAutosave(string reviewKey, int expectedRevision, DateOnly date)
    {
        Date = date;
        Edit.ExpectedRevision = expectedRevision;
        try
        {
            var result = _reviews.Save(JournalId, reviewKey, Edit);
            if (result.Conflict)
            {
                Response.StatusCode = StatusCodes.Status409Conflict;
                return new JsonResult(new
                {
                    saved = false,
                    conflict = true,
                    currentRevision = result.Annotation.Revision,
                    message = "This review changed in another window. Reload the current values before saving again."
                });
            }

            var day = GetFilteredDay(date, reviewKey);
            var trade = day.CompletedTrades.Concat(day.OpenTrades).FirstOrDefault(item => item.Trade.ReviewKey == reviewKey)?.Trade;
            object? tradePayload = trade is null
                ? null
                : new { fees = trade.Fees, netPnl = trade.NetPnl, exchangeFees = trade.ExchangeFees, nfaFees = trade.NfaFees, clearingFees = trade.ClearingFees, hasAllInOverride = result.Annotation.AllInCommission.HasValue, hasComponentOverride = result.Annotation.ExchangeFees.HasValue || result.Annotation.NfaFees.HasValue || result.Annotation.ClearingFees.HasValue, hasReviewNotes = trade.HasReviewNotes, hasReviewImages = trade.HasReviewImages };

            return new JsonResult(new
            {
                saved = true,
                revision = result.Annotation.Revision,
                updatedUtc = result.Annotation.UpdatedUtc,
                trade = tradePayload,
                day = day.Summary
            });
        }
        catch (ArgumentException exception)
        {
            Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            return new JsonResult(new { saved = false, message = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            return new JsonResult(new { saved = false, message = exception.Message });
        }
    }

    public IActionResult OnPostAttachSetup(Guid tradeId, Guid setupVersionId, TradeSetupRole role, DateOnly date, string reviewKey)
    {
        Date = date;
        Focus = reviewKey;
        Section = "setups";
        try
        {
            (_setups ?? throw new InvalidOperationException("Setup tracking is not available.")).AttachToTrade(JournalId, tradeId, setupVersionId, role);
            return RedirectToPage(new { journalId = JournalId, date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), focus = reviewKey, section = "setups", saved = true });
        }
        catch (InvalidOperationException exception)
        {
            LoadDay();
            ErrorMessage = exception.Message;
            return Page();
        }
    }

    public IActionResult OnPostSaveSetupEvaluation(Guid tradeSetupId, DateOnly date, string reviewKey)
    {
        Date = date;
        Focus = reviewKey;
        Section = "setups";
        try
        {
            (_setups ?? throw new InvalidOperationException("Setup tracking is not available.")).SaveEvaluations(JournalId, tradeSetupId, SetupCriterionEvaluations);
            if (IsAjaxRequest()) return new JsonResult(new { saved = true, day = GetFilteredDay(date, reviewKey).Summary });
            return RedirectToPage(new { journalId = JournalId, date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), focus = reviewKey, section = "setups", saved = true });
        }
        catch (InvalidOperationException exception)
        {
            if (IsAjaxRequest()) return BadRequest(new { saved = false, message = exception.Message });
            LoadDay();
            ErrorMessage = exception.Message;
            return Page();
        }
        catch (ArgumentException exception)
        {
            if (IsAjaxRequest()) return BadRequest(new { saved = false, message = exception.Message });
            LoadDay();
            ErrorMessage = exception.Message;
            return Page();
        }
    }

    public IActionResult OnPostSetSetupRole(Guid tradeSetupId, TradeSetupRole role, DateOnly date, string reviewKey)
    {
        Date = date;
        Focus = reviewKey;
        Section = "setups";
        try
        {
            if (!(_setups ?? throw new InvalidOperationException("Setup tracking is not available.")).SetRole(JournalId, tradeSetupId, role))
                throw new InvalidOperationException("The trade setup association could not be found.");
            return RedirectToPage(new { journalId = JournalId, date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), focus = reviewKey, section = "setups", saved = true });
        }
        catch (InvalidOperationException exception)
        {
            LoadDay();
            ErrorMessage = exception.Message;
            return Page();
        }
    }

    public IActionResult OnPostRemoveSetup(Guid tradeSetupId, DateOnly date, string reviewKey)
    {
        Date = date;
        Focus = reviewKey;
        Section = "setups";
        try
        {
            if (!(_setups ?? throw new InvalidOperationException("Setup tracking is not available.")).RemoveFromTrade(JournalId, tradeSetupId))
                throw new InvalidOperationException("The trade setup association could not be found.");
            return RedirectToPage(new { journalId = JournalId, date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), focus = reviewKey, section = "setups", saved = true });
        }
        catch (InvalidOperationException exception)
        {
            LoadDay();
            ErrorMessage = exception.Message;
            return Page();
        }
    }

    public IActionResult OnPostAutosaveDailyJournal(string dailyJournalStateJson, int expectedRevision, DateOnly date)
    {
        Date = date;
        try
        {
            var result = _reviews.SaveDailyJournal(JournalId, date, dailyJournalStateJson, expectedRevision, "autosaved");
            if (result.Conflict)
            {
                Response.StatusCode = StatusCodes.Status409Conflict;
                return new JsonResult(new
                {
                    saved = false,
                    conflict = true,
                    currentRevision = result.Entry.Revision,
                    message = "This daily journal changed in another window. Reload the latest values before saving again."
                });
            }

            return new JsonResult(new
            {
                saved = true,
                revision = result.Entry.Revision,
                updatedUtc = result.Entry.UpdatedUtc,
                hasDailyJournal = !string.IsNullOrWhiteSpace(LexicalPlainText.Extract(result.Entry.Text))
            });
        }
        catch (ArgumentException exception)
        {
            Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            return new JsonResult(new { saved = false, message = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            return new JsonResult(new { saved = false, message = exception.Message });
        }
    }

    public async Task<IActionResult> OnPostUploadReviewImageAsync(string reviewKey, DateOnly date, IFormFile? image, CancellationToken cancellationToken)
    {
        if (image is not { Length: > 0 }) return BadRequest(new { saved = false, message = "Choose or paste an image first." });
        try
        {
            await using var stream = image.OpenReadStream();
            var attachment = await _reviews.SaveAttachmentAsync(JournalId, reviewKey, stream, image.FileName, image.ContentType, image.Length, cancellationToken: cancellationToken);
            var url = Url.Page("/Review", "Attachment", new { journalId = JournalId, attachmentId = attachment.Id });
            return new JsonResult(new
            {
                saved = true,
                image = new { id = attachment.Id, src = url, altText = attachment.OriginalFileName },
                attachment = new { id = attachment.Id, url, captionUrl = Url.Page("/Review", "UpdateAttachmentCaption", new { journalId = JournalId }), originalFileName = attachment.OriginalFileName, caption = attachment.Caption, length = attachment.Length },
                day = GetFilteredDay(date, reviewKey).Summary
            });
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { saved = false, message = exception.Message });
        }
    }

    public async Task<IActionResult> OnPostAttachAsync(string reviewKey, DateOnly date, CancellationToken cancellationToken = default)
    {
        Date = date;
        Focus = reviewKey;
        Section = "media";
        try
        {
            if (Screenshot is not { Length: > 0 })
                throw new InvalidOperationException("Choose an image before attaching it.");

            await using var content = Screenshot.OpenReadStream();
            var attachment = await _reviews.SaveAttachmentAsync(JournalId, reviewKey, content, Screenshot.FileName, Screenshot.ContentType, Screenshot.Length, AttachmentCaption, cancellationToken);
            if (IsAjaxRequest())
            {
                return new JsonResult(new
                {
                    saved = true,
                    day = GetFilteredDay(date, reviewKey).Summary,
                    attachment = new
                    {
                        id = attachment.Id,
                        url = Url.Page("/Review", "Attachment", new { journalId = JournalId, attachmentId = attachment.Id }),
                        captionUrl = Url.Page("/Review", "UpdateAttachmentCaption", new { journalId = JournalId }),
                        originalFileName = attachment.OriginalFileName,
                        caption = attachment.Caption,
                        length = attachment.Length
                    }
                });
            }

            return RedirectToPage(new
            {
                journalId = JournalId,
                date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                focus = reviewKey,
                section = "media",
                saved = true
            });
        }
        catch (InvalidOperationException exception)
        {
            if (IsAjaxRequest())
            {
                Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                return new JsonResult(new { saved = false, message = exception.Message });
            }

            LoadDay();
            ErrorMessage = exception.Message;
            return Page();
        }
    }

    public IActionResult OnPostRevert(string reviewKey, int expectedRevision, int targetRevision, DateOnly date)
    {
        try
        {
            _reviews.Revert(JournalId, reviewKey, expectedRevision, targetRevision);
            return RedirectToPage(new { journalId = JournalId, date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), focus = reviewKey, saved = true });
        }
        catch (InvalidOperationException exception)
        {
            Date = date;
            LoadDay();
            ErrorMessage = exception.Message;
            return Page();
        }
    }

    public IActionResult OnPostRemoveAttachment(Guid attachmentId, DateOnly date, string? focus)
    {
        var removed = _reviews.RemoveAttachment(JournalId, attachmentId);
        if (IsAjaxRequest())
        {
            if (!removed)
            {
                return NotFound(new { removed = false, message = "The attachment could not be found." });
            }

            bool? hasReviewImages = string.IsNullOrWhiteSpace(focus) ? null : _reviews.GetAttachments(JournalId, focus).Count > 0;
            return new JsonResult(new { removed = true, attachmentId, hasReviewImages, day = GetFilteredDay(date, focus).Summary });
        }

        return RedirectToPage(new { journalId = JournalId, date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), focus, section = "media", saved = true });
    }

    public IActionResult OnPostUpdateAttachmentCaption(Guid attachmentId, string reviewKey, string? caption, DateOnly date, string? focus)
    {
        try
        {
            var updated = _reviews.UpdateAttachmentCaption(JournalId, reviewKey, attachmentId, caption);
            if (updated is null)
                return IsAjaxRequest() ? NotFound(new { saved = false, message = "The attachment could not be found." }) : NotFound();

            if (IsAjaxRequest())
                return new JsonResult(new { saved = true, caption = updated.Caption });

            return RedirectToPage(new
            {
                journalId = JournalId,
                date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                focus = focus ?? reviewKey,
                section = "media",
                saved = true
            });
        }
        catch (ArgumentException exception)
        {
            if (IsAjaxRequest())
            {
                Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                return new JsonResult(new { saved = false, message = exception.Message });
            }

            Date = date;
            Focus = focus ?? reviewKey;
            Section = "media";
            LoadDay();
            ErrorMessage = exception.Message;
            return Page();
        }
        catch (InvalidOperationException exception)
        {
            if (IsAjaxRequest())
            {
                Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                return new JsonResult(new { saved = false, message = exception.Message });
            }

            Date = date;
            Focus = focus ?? reviewKey;
            Section = "media";
            LoadDay();
            ErrorMessage = exception.Message;
            return Page();
        }
    }

    public IActionResult OnGetAttachment(Guid attachmentId)
    {
        var attachment = _reviews.GetAttachment(JournalId, attachmentId);
        if (attachment is null) return NotFound();
        var path = _reviews.GetAttachmentPath(JournalId, attachment);
        return path is null
            ? NotFound()
            : File(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), attachment.ContentType);
    }

    public string LocalTime(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, TimeZoneCatalog.Resolve(Day.Journal.TimeZone)).ToString("MMM d, yyyy · h:mm tt", CultureInfo.InvariantCulture);

    public string ReviewDate(Trade trade)
    {
        var value = trade.ExitUtc.HasValue && trade.Status.Equals("closed", StringComparison.OrdinalIgnoreCase) ? trade.ExitUtc.Value : trade.EntryUtc;
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(value, TimeZoneCatalog.Resolve(Day.Journal.TimeZone)).DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public string DomId(string reviewKey) => "review-" + new string(reviewKey.Where(character => char.IsLetterOrDigit(character) || character is '-' or '_').ToArray());

    public string DecimalInput(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>The journal filter for this request, or null when there is no request (unit tests) or no journal.</summary>
    public JournalFilterScope? FilterScope
    {
        get
        {
            if (_filterResolved) return _filterScope;
            _filterResolved = true;
            var journal = HttpContext is null ? null : _database.GetJournal(JournalId);
            _filterScope = journal is null ? null : JournalFilterRequest.Resolve(HttpContext!, journal);
            return _filterScope;
        }
    }

    private JournalFilterScope? _filterScope;
    private bool _filterResolved;

    /// <summary>Builds the day statistics and every completed trade's report card from one read of the journal.</summary>
    private void BuildSessionPlanCard(DateOnly date)
    {
        var journal = Day.Journal.Id == Guid.Empty ? _database.GetJournal(JournalId) : Day.Journal;
        if (journal is null) return;
        var plan = _database.GetSessionPlan(JournalId, date);
        var checks = plan.Exists
            ? SessionPlanCheck.Check(plan, Day.CompletedTrades.Select(item => item.Trade), journal.TimeZone, _database.GetSessionPlanHistory(JournalId, date))
            : Array.Empty<DayFlag>();
        var aiEnabled = HttpContext?.RequestServices.GetService(typeof(Microsoft.Extensions.Options.IOptions<AiOptions>)) is Microsoft.Extensions.Options.IOptions<AiOptions> options && options.Value.Enabled;
        SessionPlanCard = new SessionPlanCardViewModel(JournalId, date, plan, checks, aiEnabled,
            $"/journal/{JournalId:D}/review?date={date:yyyy-MM-dd}", _database.GetDailyLimitSettings(JournalId).MaxDailyLoss,
            TempData?["SessionPlanFlash"] as string, TempData?["SessionPlanFlashTone"] as string);
    }

    private void BuildDayInsights()
    {
        if (Day.CompletedTradeCount == 0) return;
        var journal = Day.Journal.Id == Guid.Empty ? _database.GetJournal(JournalId) : Day.Journal;
        if (journal is null) return;
        var trades = FilterScope?.Apply(_database.GetAllTrades(JournalId)) ?? _database.GetAllTrades(JournalId);
        var history = DailyTradeAggregation.Build(trades, journal.TimeZone);
        var annotations = _database.GetTradeReviewAnnotations(JournalId);
        var dayTrades = Day.CompletedTrades.Select(item => item.Trade).ToArray();
        DayStats = DayStatsViewModel.Build(_database, journal, Day.Date, history, dayTrades, Day.OpenTradeCount, FilterScope?.IsActive == true, "review-day-stats", context: "review", chartsOpen: false, annotations: annotations, market: _market);
        ReportCards = TradeReportCards.Build(new TradeReportCardSources
        {
            Date = Day.Date,
            DayTrades = dayTrades.Where(trade => trade.ExitUtc.HasValue && trade.Status.Equals("closed", StringComparison.OrdinalIgnoreCase)).ToArray(),
            History = trades,
            Annotations = annotations,
            SetupNames = (_setups ?? new TradingSetupService(_database)).GetPrimarySetupNames(JournalId),
            Limits = _database.GetDailyLimitSettings(JournalId),
            TimeZoneId = journal.TimeZone,
            BarsAfterExits = LoadBarsAfterExits(dayTrades)
        });
    }

    /// <summary>The finest bars each traded symbol has from its first exit of the day until half an hour after its last.</summary>
    private IReadOnlyDictionary<string, ExitBars> LoadBarsAfterExits(IReadOnlyList<Trade> trades)
    {
        var bars = new Dictionary<string, ExitBars>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in trades.Where(trade => trade.ExitUtc.HasValue).GroupBy(trade => trade.Symbol, StringComparer.OrdinalIgnoreCase))
        {
            var available = _database.GetBarSeriesAvailability(JournalId, group.Key);
            var finest = available.Where(series => series.IntervalMinutes > 0 && series.HasBars).OrderBy(series => series.IntervalMinutes).FirstOrDefault();
            if (finest is null) continue;
            var start = group.Min(trade => trade.ExitUtc!.Value);
            var end = group.Max(trade => trade.ExitUtc!.Value) + TradeReportCards.AfterExitWindow;
            if (finest.FirstEventUtc > end || finest.LastEventUtc < start) continue;
            var window = _database.GetBarWindow(JournalId, group.Key, start, end, finest.Interval);
            if (window.Bars.Count > 0) bars[group.Key] = new ExitBars(window.Bars, window.ResolvedInterval);
        }
        return bars;
    }

    private DailyReviewModel GetFilteredDay(DateOnly date, string? focusReviewKey = null) => _reviews.GetDay(JournalId, date, FilterScope, ShowHidden, focusReviewKey ?? Focus);

    private bool IsAjaxRequest() => string.Equals(Request.Headers["X-Requested-With"].ToString(), "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);

    private void LoadDay()
    {
        Day = GetFilteredDay(Date ?? _reviews.GetDefaultDate(JournalId, FilterScope));
        MaeTargets = _database.GetMaeTargetSettings(JournalId);
    }

    private BarQueryResult GetTradeBarQuery(Trade trade, string? interval) => TradeBarQueries.GetTradeBarQuery(_database, trade, interval);

    private static IReadOnlyList<string> BuildAvailableBarIntervals(IReadOnlyList<BarSeriesAvailability> series)
    {
        var intervals = series
            .Where(x => x.IntervalMinutes > 0)
            .Select(x => BarIntervals.Format(x.IntervalMinutes))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (series.Any(x => x.IntervalMinutes == 1 && x.HasBars))
        {
            intervals.Add("2m");
            intervals.Add("5m");
        }

        return intervals
            .OrderBy(x => BarIntervals.TryGetMinutes(x, out var minutes) ? minutes : int.MaxValue)
            .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? NextTradeKey(DailyReviewModel day, string reviewKey)
    {
        var keys = day.CompletedTrades.Concat(day.OpenTrades).Select(item => item.Trade.ReviewKey).ToArray();
        var index = Array.IndexOf(keys, reviewKey);
        return index >= 0 && index + 1 < keys.Length ? keys[index + 1] : null;
    }

    private static string? FirstTradeKey(DailyReviewModel day) => day.CompletedTrades.Concat(day.OpenTrades).Select(item => item.Trade.ReviewKey).FirstOrDefault();
}

/// <summary>The Review page's session plan card: the plan, how the day's trades compare, and the experiment result.</summary>
public sealed record SessionPlanCardViewModel(Guid JournalId, DateOnly Date, SessionPlan Plan, IReadOnlyList<DayFlag> Checks, bool AiEnabled,
    string ReturnUrl, decimal? RuleMaxLoss, string? Flash, string? FlashTone)
{
    public string DateText => Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    public string ActionPath(string handler) => $"/journal/{JournalId:D}/next-day?handler={handler}&date={DateText}";
    public string BriefPath => $"/journal/{JournalId:D}/next-day?date={DateText}";
}
