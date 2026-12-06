using TradeFoundry.Publishing;

namespace TradeFoundry.Core;

/// <param name="IncludeTearSheet">Publish selected tear-sheet indicators (risk, trade dynamics, calendar and R-multiple groups).</param>
public sealed record PublishingSettings(string DestinationUrl = "", string Title = "", string Introduction = "", string GoogleTagScript = "", bool IncludeTearSheet = false);
public sealed record PublishingState(PublishingSettings Settings, string ProtectedToken, PublicationUpload? Draft,
    PublicationStatus? RemoteStatus, DateTimeOffset? LastSuccessUtc, PublishedIndex? Published = null);

/// <summary>
/// What the live public site shows, kept apart from the preview draft so creating a new preview doesn't hide links to the
/// snapshot that is still published.
/// </summary>
public sealed record PublishedIndex(Guid SnapshotId, IReadOnlyList<string> TradeIds, IReadOnlyList<PublishedIndexDay> Days)
{
    public static PublishedIndex From(PublicationSnapshot snapshot) => new(snapshot.SnapshotId,
        snapshot.Days.SelectMany(day => day.Trades).Select(trade => trade.Id).OfType<string>().ToArray(),
        snapshot.Days.Select(day => new PublishedIndexDay(day.Date, day.Trades.Count)).ToArray());

    public bool HasTrade(string id) => TradeIds.Contains(id, StringComparer.Ordinal);
    public bool HasDay(DateOnly date, int tradeCount) => Days.Any(day => day.Date == date && day.Trades == tradeCount);
}

public sealed record PublishedIndexDay(DateOnly Date, int Trades);
