using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Publishing;

namespace TradeFoundry.Services;

public sealed class PublicationWorkflow(TradeFoundryDb database, PublicationExportService exporter,
    IDataProtectionProvider protection, IHttpClientFactory clients)
{
    /// <summary>Data Protection purpose for publishing tokens; backups unprotect and restores re-protect with it.</summary>
    public const string TokenPurpose = "TradeFoundry.PublicationToken.v1";
    private readonly IDataProtector _protector = protection.CreateProtector(TokenPurpose);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    public async Task SaveSettings(Guid journalId, PublishingSettings settings, string? token, CancellationToken cancellationToken)
    {
        await Locked(journalId, async () =>
        {
            var destination = Destination(settings.DestinationUrl);
            if (settings.GoogleTagScript.Length > 16000) throw new InvalidOperationException("Google tag script must be within 16,000 characters.");
            if (string.IsNullOrWhiteSpace(settings.Title) || settings.Title.Length > 150 || settings.Introduction.Length > 64000)
                throw new InvalidOperationException("Provide a public title up to 150 characters and an introduction within the editor's 64,000-character limit.");
            PublicationContent.Validate(PublicationExportService.ConvertContent(settings.Introduction,
                _ => throw new InvalidOperationException("Introduction images are not supported.")), new HashSet<string>());
            var current = database.GetPublishingState(journalId);
            var secret = string.IsNullOrWhiteSpace(token) ? current.ProtectedToken : _protector.Protect(token.Trim());
            if (string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("Enter the website's publishing token.");
            if (!string.IsNullOrWhiteSpace(token) && token.Trim().Length is < 32 or > 4096)
                throw new InvalidOperationException("Publishing tokens must contain between 32 and 4,096 characters.");
            if (!string.IsNullOrWhiteSpace(token) && token.Trim().Any(c => c < 33 || c > 126))
                throw new InvalidOperationException("Publishing tokens must use printable ASCII characters without spaces.");
            database.SavePublishingSettings(journalId, settings with { DestinationUrl = destination.AbsoluteUri, Title = settings.Title.Trim(), Introduction = settings.Introduction.Trim() }, secret);
            await Task.CompletedTask;
        }, cancellationToken);
    }

    public async Task RefreshStatus(Guid journalId, CancellationToken cancellationToken) => await Locked(journalId, async () =>
    {
        var state = database.GetPublishingState(journalId);
        var status = await Request<PublicationStatus>(state, HttpMethod.Get, null, cancellationToken);
        var draftIsLive = state.Draft is not null && state.Draft.Snapshot.SnapshotId == status.SnapshotId;
        database.SavePublicationStatus(journalId, status, draftIsLive);
        if (draftIsLive && state.Published?.SnapshotId != status.SnapshotId) database.SavePublishedIndex(journalId, PublishedIndex.From(state.Draft!.Snapshot));
    }, cancellationToken);

    public async Task Preview(Guid journalId, JournalFilterScope? filter, CancellationToken cancellationToken) => await Locked(journalId,
        () => PrepareDraft(journalId, filter, cancellationToken), cancellationToken);

    // Skips the review step: builds a fresh snapshot and publishes it in one locked operation. The snapshot is
    // kept as the draft first, so a timed-out request can be retried as "Publish this exact snapshot".
    // <paramref name="check"/> can refuse the built snapshot (returning why) before anything is sent.
    public async Task PublishNow(Guid journalId, JournalFilterScope? filter, CancellationToken cancellationToken,
        Func<PublicationSnapshot, string?>? check = null) => await Locked(journalId, async () =>
    {
        var upload = await PrepareDraft(journalId, filter, cancellationToken);
        if (check?.Invoke(upload.Snapshot) is { } problem) throw new InvalidOperationException(problem);
        var status = await Request<PublicationStatus>(database.GetPublishingState(journalId), HttpMethod.Put, upload, cancellationToken);
        database.SavePublicationStatus(journalId, status, published: true);
        database.SavePublishedIndex(journalId, PublishedIndex.From(upload.Snapshot));
    }, cancellationToken);

    private async Task<PublicationUpload> PrepareDraft(Guid journalId, JournalFilterScope? filter, CancellationToken cancellationToken)
    {
        var state = database.GetPublishingState(journalId);
        var status = await Request<PublicationStatus>(state, HttpMethod.Get, null, cancellationToken);
        database.SavePublicationStatus(journalId, status);
        if (status.BoundJournalId is not null && status.BoundJournalId != journalId)
            throw new InvalidOperationException("This website is bound to a different journal. Reset its binding from that journal before publishing here.");
        var snapshot = exporter.Build(journalId, state.Settings, filter);
        var upload = new PublicationUpload(status.Revision, snapshot);
        if (JsonSerializer.SerializeToUtf8Bytes(upload, PublicationJson.Options).Length > PublicationJson.MaxUploadBytes)
            throw new InvalidOperationException("The publication exceeds the 128 MB upload limit. Reduce embedded image sizes before publishing.");
        database.SavePublicationDraft(journalId, upload);
        return upload;
    }

    public async Task Publish(Guid journalId, Guid snapshotId, CancellationToken cancellationToken) => await Locked(journalId, async () =>
    {
        var state = database.GetPublishingState(journalId);
        if (state.Draft is null || state.Draft.Snapshot.SnapshotId != snapshotId)
            throw new InvalidOperationException("The preview changed or no longer exists. Review the current preview before publishing.");
        var status = await Request<PublicationStatus>(state, HttpMethod.Put, state.Draft, cancellationToken);
        database.SavePublicationStatus(journalId, status, published: true);
        database.SavePublishedIndex(journalId, PublishedIndex.From(state.Draft.Snapshot));
    }, cancellationToken);

    public async Task Unpublish(Guid journalId, long expectedRevision, bool resetBinding, CancellationToken cancellationToken) => await Locked(journalId, async () =>
    {
        var state = database.GetPublishingState(journalId);
        var status = await Request<PublicationStatus>(state, HttpMethod.Delete, new PublicationDelete(expectedRevision, journalId, resetBinding), cancellationToken);
        database.SavePublicationStatus(journalId, status);
    }, cancellationToken);

    private async Task Locked(Guid id, Func<Task> work, CancellationToken cancellationToken)
    {
        var gate = _gates.GetOrAdd(id, _ => new(1));
        await gate.WaitAsync(cancellationToken);
        try { await work(); } finally { gate.Release(); }
    }

    public static Uri Destination(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback))
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new InvalidOperationException("Use an HTTPS website URL without credentials, query, or fragment. HTTP is allowed only for local loopback testing.");
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    /// <summary>The website's address and what its live snapshot contains. A newer, unpublished preview doesn't change it.</summary>
    public sealed record PublishedSite(Uri SiteUrl, PublishedIndex Index);

    public PublishedSite? Published(Guid journalId)
    {
        var state = database.GetPublishingState(journalId);
        if (string.IsNullOrWhiteSpace(state.Settings.DestinationUrl) || string.IsNullOrEmpty(state.ProtectedToken) || state.RemoteStatus?.SnapshotId is not { } live) return null;
        // Sites published before the index was kept: the draft is the live snapshot only while their ids match.
        var index = state.Published?.SnapshotId == live ? state.Published
            : state.Draft?.Snapshot.SnapshotId == live ? PublishedIndex.From(state.Draft.Snapshot) : null;
        if (index is null) return null;
        try { return new(Destination(state.Settings.DestinationUrl), index); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The website this journal publishes to, published or not; null when publishing isn't set up.</summary>
    public Uri? ConfiguredSite(Guid journalId)
    {
        var state = database.GetPublishingState(journalId);
        if (string.IsNullOrWhiteSpace(state.Settings.DestinationUrl) || string.IsNullOrEmpty(state.ProtectedToken)) return null;
        try { return Destination(state.Settings.DestinationUrl); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Hosts a shared image on the public website, for platforms that fetch images by URL and for link previews.</summary>
    public async Task<ShareMediaResult> UploadShareMedia(Guid journalId, string id, ShareMediaUpload upload, CancellationToken cancellationToken)
    {
        PublicationValidation.ValidateShareMedia(id, upload);
        return await Request<ShareMediaResult>(database.GetPublishingState(journalId), HttpMethod.Put, upload, cancellationToken, $"api/v1/share-media/{id}");
    }

    private async Task<T> Request<T>(PublishingState state, HttpMethod method, object? body, CancellationToken cancellationToken, string path = "api/v1/publication")
    {
        var destination = Destination(state.Settings.DestinationUrl);
        string token;
        try { token = _protector.Unprotect(state.ProtectedToken); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
        { throw new InvalidOperationException("The saved publishing token cannot be read. Enter and save it again."); }
        using var request = new HttpRequestMessage(method, new Uri(destination, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: PublicationJson.Options);
        using var response = await clients.CreateClient("Publication").SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) throw new InvalidOperationException("The website rejected the publishing token. Check the saved token and server configuration.");
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound && path != "api/v1/publication")
                throw new InvalidOperationException("The public website doesn't accept shared images yet. Deploy the updated public reader.");
            if (response.StatusCode == System.Net.HttpStatusCode.RequestEntityTooLarge) throw new InvalidOperationException("The website or reverse proxy rejected the upload size. Check its request body limit.");
            var message = $"Publishing request failed (HTTP {(int)response.StatusCode}).";
            try
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (json.RootElement.TryGetProperty("error", out var error) && error.GetString() is { } detail) message = detail[..Math.Min(detail.Length, 1000)];
            }
            catch (JsonException) { }
            throw new InvalidOperationException(message);
        }
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is null || !(mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The destination returned a web page or another non-JSON response instead of the publication API. Use the public journal website's base URL and check that /api/v1/publication reaches the public journal app.");
        try
        {
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (typeof(T) == typeof(PublicationStatus) && (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("revision", out _)
                || !document.RootElement.TryGetProperty("boundJournalId", out _)
                || !document.RootElement.TryGetProperty("snapshotId", out _)
                || !document.RootElement.TryGetProperty("publishedUtc", out _)))
                throw new JsonException("Missing publication status fields.");
            return document.RootElement.Deserialize<T>(PublicationJson.Options) ?? throw new JsonException("Missing publication status.");
        }
        catch (JsonException)
        { throw new InvalidOperationException("The public website returned invalid or incompatible publication status JSON. Check the destination URL and that the public journal app is running a compatible version."); }
        catch (IOException)
        { throw new InvalidOperationException("The public website's response could not be read completely. Check the network connection and reverse proxy, then retry."); }
    }
}
