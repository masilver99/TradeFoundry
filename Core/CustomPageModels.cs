namespace TradeFoundry.Core;

/// <summary>A trader-named page in the sidebar that collects tiles pinned from the report pages.</summary>
public sealed record CustomPage(Guid Id, Guid JournalId, string Name, int Position, int Revision, IReadOnlyList<CustomPageTile> Tiles)
{
    public string Url => $"/journal/{JournalId:D}/pages/{Id:D}";
}

/// <summary>
/// A tile pinned to a custom page. <see cref="TileKey"/> is the tile's command-palette anchor on its
/// <see cref="Source"/> page; <see cref="Title"/> is the heading it had when it was pinned.
/// </summary>
public sealed record CustomPageTile(Guid Id, string Source, string TileKey, string Title, int Position);

/// <summary>The report pages whose tiles can be pinned, keyed by the source name stored with each tile.</summary>
public static class CustomPageSources
{
    public static readonly IReadOnlyDictionary<string, string> Routes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["overview"] = "overview",
        ["analytics"] = "analytics",
        ["indicators"] = "indicators"
    };

    public static bool IsKnown(string? source) => source is not null && Routes.ContainsKey(source);

    public static string Path(Guid journalId, string source) => $"/journal/{journalId:D}/{Routes[source]}";

    /// <summary>The source key for a layout's active navigation item, or null when the page has no pinnable tiles.</summary>
    public static string? ForActiveNav(string? activeNav) => activeNav switch
    {
        "overview" => "overview",
        "analysis" => "analytics",
        "indicators" => "indicators",
        _ => null
    };
}

/// <summary>The page changed since the caller read it (another tab pinned, unpinned, or reordered).</summary>
public sealed class CustomPageConflictException(string message, int currentRevision) : InvalidOperationException(message)
{
    public int CurrentRevision { get; } = currentRevision;
}
