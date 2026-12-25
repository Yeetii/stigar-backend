using Stigar.Core.Models;

namespace Stigar.Core.Services.Postgres.Spatial.Ingestion;

/// <summary>Outcome of an admin_level=2 country discovery/fetch.</summary>
public sealed record CountryIngestionResult(
    int Requested,
    int Discovered,
    int AlreadyStored,
    int FeaturesUpserted,
    int Failed);

/// <summary>
/// Restores on-demand Overpass ingestion for the PostGIS-backed workers. When a storage tile
/// covering a route has not been queried yet, the matching OSM features are fetched from
/// Overpass and upserted into the PostGIS domain tables before the spatial lookup runs.
/// </summary>
public interface IOsmFeatureIngestionService
{
    Task<OsmIngestionResult> EnsurePeaksAsync(
        IEnumerable<Coordinate> routePoints,
        CancellationToken cancellationToken = default);

    Task<OsmIngestionResult> EnsureProtectedAreasAsync(
        IEnumerable<Coordinate> routePoints,
        CancellationToken cancellationToken = default);

    Task<OsmIngestionResult> EnsureAdminBoundariesAsync(
        IEnumerable<Coordinate> routePoints,
        int adminLevel,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Like <see cref="EnsureAdminBoundariesAsync(IEnumerable{Coordinate}, int, CancellationToken)"/>
    /// but re-queries the tile when <paramref name="forceRefresh"/> is true, ignoring existing
    /// tile-query markers.
    /// </summary>
    Task<OsmIngestionResult> EnsureAdminBoundariesAsync(
        IEnumerable<Coordinate> routePoints,
        int adminLevel,
        bool forceRefresh,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Discovers and stores admin_level=2 country boundaries (one row per ISO 3166-1 alpha-2
    /// code). With no filters, every missing country is fetched; explicit <paramref name="countryCodes"/>
    /// or <paramref name="osmIds"/> force-refetch those countries through Overpass discovery,
    /// including ones that are not stored yet.
    /// </summary>
    Task<CountryIngestionResult> EnsureCountriesAsync(
        IReadOnlyList<string>? countryCodes,
        IReadOnlyList<(string osmType, long osmId)>? osmIds,
        CancellationToken cancellationToken = default);
}

/// <summary>Counts observed while ensuring that the OSM features covering a route are stored.</summary>
public sealed record OsmIngestionResult(
    int TilesQueried,
    int FeaturesFetched,
    int FeaturesUpserted,
    int TilesFailed)
{
    public static OsmIngestionResult Empty { get; } = new(0, 0, 0, 0);

    public bool AnyWorkDone => TilesQueried > 0 || TilesFailed > 0;

    /// <summary>Milliseconds spent in Overpass HTTP calls.</summary>
    public long OverpassFetchMs { get; init; }

    /// <summary>Milliseconds spent upserting fetched features into PostGIS.</summary>
    public long UpsertMs { get; init; }

    /// <summary>Milliseconds spent in the tile-query bookkeeping reads/writes.</summary>
    public long TileDbMs { get; init; }
}
