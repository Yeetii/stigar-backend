using System.Diagnostics;
using System.Globalization;
using BAMCIS.GeoJSON;
using Microsoft.Extensions.Logging;
using Stigar.Core.Constants;
using Stigar.Core.Geo;
using Stigar.Core.Models;

namespace Stigar.Core.Services.Postgres.Spatial.Ingestion;

/// <summary>
/// Queries Overpass for storage tiles that cover a route and writes the returned features into
/// the PostGIS domain tables. A tile is queried at most once per kind (and, for admin boundaries,
/// per admin level): successful queries are recorded in <see cref="IOsmTileQueryRepository"/> and
/// skipped thereafter, while failed or partial queries are deliberately left unmarked so the next
/// run retries them.
/// </summary>
public sealed class OsmFeatureIngestionService(
    OverpassClient overpassClient,
    IOsmTileQueryRepository tileQueries,
    IPeakRepository peaks,
    IProtectedAreaRepository protectedAreas,
    IAdminBoundaryRepository adminBoundaries,
    ILogger<OsmFeatureIngestionService> logger) : IOsmFeatureIngestionService
{
    // Storage zooms used for the OSM feature domain tables.
    private const int PeakZoom = 11;
    private const int ProtectedAreaZoom = 8;
    private const int AdminBoundaryZoom = 6;
    private const int CountryAdminLevel = 2;
    private const int RegionAdminLevel = 4;
    private const int ForceRefetchBatchSize = 1;
    private const int DefaultCountryBatchSize = 5;

    public Task<OsmIngestionResult> EnsurePeaksAsync(
        IEnumerable<Coordinate> routePoints,
        CancellationToken cancellationToken = default)
        => EnsureTilesAsync(
            FeatureKinds.Peak,
            FeatureKinds.Peak,
            PeakZoom,
            legacyMarkerKind: null,
            forceRefresh: false,
            ToTiles(routePoints, PeakZoom),
            (sw, ne, ct) => overpassClient.GetPeaks(sw, ne, ct),
            feature => new StoredFeature(feature, FeatureKinds.Peak, PeakZoom),
            (features, ct) => peaks.BulkUpsert(features, ct),
            cancellationToken);

    public Task<OsmIngestionResult> EnsureProtectedAreasAsync(
        IEnumerable<Coordinate> routePoints,
        CancellationToken cancellationToken = default)
        => EnsureTilesAsync(
            FeatureKinds.ProtectedArea,
            FeatureKinds.ProtectedArea,
            ProtectedAreaZoom,
            legacyMarkerKind: null,
            forceRefresh: false,
            ToTiles(routePoints, ProtectedAreaZoom),
            (sw, ne, ct) => overpassClient.GetProtectedAreas(sw, ne, ct),
            feature => new StoredFeature(feature, FeatureKinds.ProtectedArea, ProtectedAreaZoom),
            (features, ct) => protectedAreas.BulkUpsert(features, ct),
            cancellationToken);

    public Task<OsmIngestionResult> EnsureAdminBoundariesAsync(
        IEnumerable<Coordinate> routePoints,
        int adminLevel,
        CancellationToken cancellationToken = default)
        => EnsureAdminBoundariesAsync(routePoints, adminLevel, forceRefresh: false, cancellationToken);

    public Task<OsmIngestionResult> EnsureAdminBoundariesAsync(
        IEnumerable<Coordinate> routePoints,
        int adminLevel,
        bool forceRefresh,
        CancellationToken cancellationToken = default)
    {
        var tiles = ToTiles(routePoints, AdminBoundaryZoom);
        if (adminLevel == CountryAdminLevel)
            return EnsureCountriesForTilesAsync(tiles, forceRefresh, cancellationToken);

        // Region tiles were historically marked under the shared "adminBoundary" kind. Honor
        // those legacy markers for level 4 so existing rows are not fetched again on upgrade.
        return EnsureTilesAsync(
            FeatureKinds.AdminBoundary,
            FeatureKinds.AdminBoundaryQueryKind(adminLevel),
            AdminBoundaryZoom,
            legacyMarkerKind: adminLevel == RegionAdminLevel ? FeatureKinds.AdminBoundary : null,
            forceRefresh,
            tiles,
            (sw, ne, ct) => overpassClient.GetAdminBoundaries(sw, ne, adminLevel, ct),
            feature =>
            {
                var stored = new StoredFeature(feature, FeatureKinds.AdminBoundary, AdminBoundaryZoom);
                // AdminBoundaryRepository reads the level from this property when building its
                // INSERT parameters, so it must be set before the upsert.
                stored.Properties["adminLevel"] = adminLevel.ToString(CultureInfo.InvariantCulture);
                return stored;
            },
            (features, ct) => adminBoundaries.BulkUpsert(features, ct),
            cancellationToken);
    }

    public async Task<CountryIngestionResult> EnsureCountriesAsync(
        IReadOnlyList<string>? countryCodes,
        IReadOnlyList<(string osmType, long osmId)>? osmIds,
        CancellationToken cancellationToken = default)
    {
        var requestedCodes = (countryCodes ?? [])
            .Where(static code => !string.IsNullOrWhiteSpace(code))
            .Select(static code => code.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var requestedOsmIds = (osmIds ?? []).Distinct().ToList();
        var hasFilters = requestedCodes.Count > 0 || requestedOsmIds.Count > 0;

        IReadOnlyList<CountryRelation> discovered;
        if (requestedOsmIds.Count > 0)
        {
            discovered = requestedOsmIds
                .Select(static id => new CountryRelation(id.osmType, id.osmId, CountryCode: null))
                .ToList();
        }
        else
        {
            var worldSouthWest = new Coordinate(-180, -90);
            var worldNorthEast = new Coordinate(180, 90);
            var elements = (await overpassClient.GetAdminBoundaryIds(
                worldSouthWest,
                worldNorthEast,
                CountryAdminLevel,
                isoCodes: requestedCodes.Count > 0 ? requestedCodes : null,
                cancellationToken: cancellationToken)).ToList();

            discovered = elements
                .Select(element => new CountryRelation(
                    element.osmType,
                    element.osmId,
                    AdminBoundaryCountryNormalizer.GetCountryCode(element.tags)))
                .Where(relation => relation.CountryCode is not null)
                .Where(relation => requestedCodes.Count == 0
                    || requestedCodes.Contains(relation.CountryCode!, StringComparer.OrdinalIgnoreCase))
                // Several relations can share a code (main country + overseas territories).
                // Keep all of them so the normalizer can pick the largest geometry, but avoid
                // fetching the same relation twice.
                .DistinctBy(static relation => (relation.OsmType, relation.OsmId))
                .ToList();
        }

        var existingKeys = await FindExistingRelationKeysAsync(discovered, cancellationToken);
        var units = GroupByCountryUnit(discovered);
        var alreadyStoredRelations = 0;
        var toFetch = new List<IReadOnlyList<CountryRelation>>();
        foreach (var unit in units)
        {
            // Normalization stores one row per country code (the largest relation), so any
            // stored relation of the unit means the country is already present. Otherwise the
            // whole unit is fetched so the largest geometry is chosen consistently.
            var isStored = unit.Any(relation => existingKeys.Contains(RelationKey(relation)));
            if (isStored)
                alreadyStoredRelations += unit.Count;
            if (hasFilters || !isStored)
                toFetch.Add(unit);
        }

        var maxRelationsPerRequest = hasFilters ? ForceRefetchBatchSize : DefaultCountryBatchSize;
        var totals = new CountryTotals();
        foreach (var unit in toFetch)
        {
            totals = totals.Add(await FetchAndStoreCountryUnitAsync(unit, maxRelationsPerRequest, cancellationToken));
        }

        return new CountryIngestionResult(
            Requested: hasFilters
                ? (requestedOsmIds.Count > 0 ? requestedOsmIds.Count : requestedCodes.Count)
                : discovered.Count,
            Discovered: discovered.Count,
            AlreadyStored: alreadyStoredRelations,
            FeaturesUpserted: totals.StoredCount,
            Failed: totals.FailedRelations);
    }

    private async Task<OsmIngestionResult> EnsureCountriesForTilesAsync(
        IReadOnlyList<(int x, int y)> tiles,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        if (tiles.Count == 0)
            return OsmIngestionResult.Empty;

        var markerKind = FeatureKinds.AdminBoundaryQueryKind(CountryAdminLevel);
        var tilesQueried = 0;
        var featuresFetched = 0;
        var featuresUpserted = 0;
        var tilesFailed = 0;
        long overpassFetchMs = 0;
        long upsertMs = 0;
        long tileDbMs = 0;

        foreach (var (x, y) in tiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (!forceRefresh && await TimeResult(
                        () => tileQueries.HasBeenQueried(markerKind, AdminBoundaryZoom, x, y, cancellationToken),
                        ms => tileDbMs += ms))
                    continue;

                var (southWest, northEast) = SlippyTileCalculator.TileIndexToWGS84(x, y, AdminBoundaryZoom);
                var elements = (await TimeResult(
                        () => overpassClient.GetAdminBoundaryIds(
                            southWest,
                            northEast,
                            CountryAdminLevel,
                            cancellationToken: cancellationToken),
                        ms => overpassFetchMs += ms))
                    .ToList();

                var relations = elements
                    .Select(element => new CountryRelation(
                        element.osmType,
                        element.osmId,
                        AdminBoundaryCountryNormalizer.GetCountryCode(element.tags)))
                    .Where(relation => relation.CountryCode is not null)
                    .DistinctBy(static relation => (relation.OsmType, relation.OsmId))
                    .ToList();

                var existingKeys = await TimeResult(
                    () => FindExistingRelationKeysAsync(relations, cancellationToken),
                    ms => tileDbMs += ms);
                var missing = new List<IReadOnlyList<CountryRelation>>();
                foreach (var unit in GroupByCountryUnit(relations))
                {
                    // Normalization stores one row per country code (the largest relation), so
                    // any stored relation of the unit means the country is already present.
                    if (forceRefresh || !unit.Any(relation => existingKeys.Contains(RelationKey(relation))))
                        missing.Add(unit);
                }

                var totals = new CountryTotals();
                foreach (var unit in missing)
                {
                    var unitResult = await FetchAndStoreCountryUnitAsync(
                        unit, DefaultCountryBatchSize, cancellationToken);
                    totals = totals.Add(unitResult);
                }
                featuresFetched += totals.FetchedRelations;
                featuresUpserted += totals.StoredCount;
                overpassFetchMs += totals.OverpassFetchMs;
                upsertMs += totals.UpsertMs;

                if (totals.FailedRelations > 0)
                {
                    // Leave the tile unmarked so the next request retries only the missing countries.
                    tilesFailed++;
                    continue;
                }

                await TimeVoid(
                    () => tileQueries.MarkQueried(markerKind, AdminBoundaryZoom, x, y, cancellationToken),
                    ms => tileDbMs += ms);
                tilesQueried++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                tilesFailed++;
                logger.LogWarning(
                    ex,
                    "OSM ingestion failed for country tile {X},{Y}@{Zoom}; the tile will be retried on the next run",
                    x,
                    y,
                    AdminBoundaryZoom);
            }
        }

        return new OsmIngestionResult(tilesQueried, featuresFetched, featuresUpserted, tilesFailed)
        {
            OverpassFetchMs = overpassFetchMs,
            UpsertMs = upsertMs,
            TileDbMs = tileDbMs
        };
    }

    /// <summary>
    /// Fetches and stores one country unit (the relations sharing a country code, or a single
    /// relation with no known code). Relations in a unit are requested in chunks of at most
    /// <paramref name="maxRelationsPerRequest"/> so large countries are fetched alone, but
    /// normalization runs over every returned relation so the largest geometry wins.
    /// </summary>
    private async Task<CountryTotals> FetchAndStoreCountryUnitAsync(
        IReadOnlyList<CountryRelation> unit,
        int maxRelationsPerRequest,
        CancellationToken cancellationToken)
    {
        if (unit.Count == 0)
            return new CountryTotals();

        var rawFeatures = new List<Feature>();
        var failed = 0;
        long fetchMs = 0;

        foreach (var chunk in unit.Chunk(Math.Max(1, maxRelationsPerRequest)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ids = chunk.Select(relation => (relation.OsmType, relation.OsmId)).ToList();
            var fetchStart = Stopwatch.StartNew();
            try
            {
                rawFeatures.AddRange(await overpassClient.GetAdminBoundariesByIds(ids, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "OSM country fetch failed for {Count} relation(s) ({OsmIds})",
                    chunk.Length,
                    string.Join(",", ids.Select(id => $"{id.Item1}:{id.Item2}")));
            }
            fetchMs += fetchStart.ElapsedMilliseconds;
        }

        var returnedKeys = rawFeatures
            .Select(feature => feature.Id?.Value)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key!)
            .ToHashSet(StringComparer.Ordinal);
        failed += unit.Count(relation => !returnedKeys.Contains(RelationKey(relation)));

        // A partial unit must not be stored: storing a smaller relation for the same country
        // code would mark the country present and mask the missing largest geometry forever.
        if (failed > 0)
            return new CountryTotals(rawFeatures.Count, 0, failed, fetchMs, 0);

        var stored = AdminBoundaryCountryNormalizer
            .NormalizeCountries(rawFeatures)
            .Select(feature => AdminBoundaryCountryNormalizer.ToStoredCountry(feature, AdminBoundaryZoom))
            .ToList();

        var storedCount = 0;
        var upsertStart = Stopwatch.StartNew();
        if (stored.Count > 0)
        {
            try
            {
                await adminBoundaries.BulkUpsert(stored, cancellationToken);
                storedCount = stored.Count;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed += unit.Count;
                logger.LogWarning(
                    ex,
                    "OSM country upsert failed for {Count} relation(s) ({OsmIds})",
                    stored.Count,
                    string.Join(",", unit.Select(relation => $"{relation.OsmType}:{relation.OsmId}")));
            }
        }
        var upsertMs = upsertStart.ElapsedMilliseconds;

        return new CountryTotals(rawFeatures.Count, storedCount, failed, fetchMs, upsertMs);
    }

    private async Task<HashSet<string>> FindExistingRelationKeysAsync(
        IReadOnlyList<CountryRelation> relations,
        CancellationToken cancellationToken)
    {
        if (relations.Count == 0)
            return [];

        var candidateIds = relations
            .SelectMany(static relation => new[]
            {
                $"{FeatureKinds.AdminBoundary}:{relation.OsmType}:{relation.OsmId}",
                $"{FeatureKinds.AdminBoundary}:{CountryAdminLevel}:{relation.OsmType}:{relation.OsmId}",
            })
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var existing = await adminBoundaries.GetByIds(candidateIds, cancellationToken);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var feature in existing)
        {
            var osmType = SpatialRowMapping.GetText(feature.Properties, "osmType");
            var osmId = SpatialRowMapping.GetLong(feature.Properties, "osmId");
            if (osmType is not null && osmId.HasValue)
            {
                keys.Add(RelationKey(osmType, osmId.Value));
                continue;
            }

            // Fallback for rows that only carry the id shape.
            var logicalId = feature.LogicalId;
            var separator = logicalId.IndexOf(':');
            if (separator > 0
                && long.TryParse(
                    logicalId[(separator + 1)..],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var parsed))
            {
                keys.Add(RelationKey(logicalId[..separator], parsed));
            }
        }

        return keys;
    }

    /// <summary>
    /// Splits relations into country units: relations sharing a country code stay together so
    /// <see cref="AdminBoundaryCountryNormalizer.NormalizeCountries"/> can choose the largest
    /// geometry for that country; relations without a code form a unit each.
    /// </summary>
    private static IEnumerable<IReadOnlyList<CountryRelation>> GroupByCountryUnit(
        IReadOnlyList<CountryRelation> relations)
    {
        foreach (var group in relations.GroupBy(static relation =>
                     string.IsNullOrWhiteSpace(relation.CountryCode)
                         ? RelationKey(relation)
                         : relation.CountryCode!.ToUpperInvariant()))
        {
            yield return group.ToArray();
        }
    }

    private static string RelationKey(CountryRelation relation)
        => RelationKey(relation.OsmType, relation.OsmId);

    private static string RelationKey(string osmType, long osmId)
        => $"{osmType}:{osmId}";

    private async Task<OsmIngestionResult> EnsureTilesAsync(
        string kind,
        string markerKind,
        int zoom,
        string? legacyMarkerKind,
        bool forceRefresh,
        IReadOnlyList<(int x, int y)> tiles,
        Func<Coordinate, Coordinate, CancellationToken, Task<IEnumerable<Feature>>> fetch,
        Func<Feature, StoredFeature> toStored,
        Func<IReadOnlyList<StoredFeature>, CancellationToken, Task> upsert,
        CancellationToken cancellationToken)
    {
        if (tiles.Count == 0)
            return OsmIngestionResult.Empty;

        var tilesQueried = 0;
        var featuresFetched = 0;
        var featuresUpserted = 0;
        var tilesFailed = 0;
        long overpassFetchMs = 0;
        long upsertMs = 0;
        long tileDbMs = 0;

        foreach (var (x, y) in tiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (!forceRefresh)
                {
                    if (await TimeResult(
                            () => tileQueries.HasBeenQueried(markerKind, zoom, x, y, cancellationToken),
                            ms => tileDbMs += ms))
                        continue;

                    if (legacyMarkerKind is not null
                        && await TimeResult(
                            () => tileQueries.HasBeenQueried(legacyMarkerKind, zoom, x, y, cancellationToken),
                            ms => tileDbMs += ms))
                    {
                        continue;
                    }
                }

                var (southWest, northEast) = SlippyTileCalculator.TileIndexToWGS84(x, y, zoom);
                var rawFeatures = (await TimeResult(
                        () => fetch(southWest, northEast, cancellationToken),
                        ms => overpassFetchMs += ms))
                    .ToList();
                featuresFetched += rawFeatures.Count;

                var stored = rawFeatures.Select(toStored).ToList();
                if (stored.Count > 0)
                {
                    await TimeVoid(() => upsert(stored, cancellationToken), ms => upsertMs += ms);
                    featuresUpserted += stored.Count;
                }

                await TimeVoid(
                    () => tileQueries.MarkQueried(markerKind, zoom, x, y, cancellationToken),
                    ms => tileDbMs += ms);
                tilesQueried++;

                logger.LogDebug(
                    "OSM ingestion stored {Count} {Kind} feature(s) for tile {X},{Y}@{Zoom}",
                    stored.Count,
                    kind,
                    x,
                    y,
                    zoom);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Leave the tile unmarked so the next run retries it.
                tilesFailed++;
                logger.LogWarning(
                    ex,
                    "OSM ingestion failed for {Kind} tile {X},{Y}@{Zoom}; the tile will be retried on the next run",
                    kind,
                    x,
                    y,
                    zoom);
            }
        }

        return new OsmIngestionResult(tilesQueried, featuresFetched, featuresUpserted, tilesFailed)
        {
            OverpassFetchMs = overpassFetchMs,
            UpsertMs = upsertMs,
            TileDbMs = tileDbMs
        };
    }

    private static List<(int x, int y)> ToTiles(IEnumerable<Coordinate> routePoints, int zoom)
        => (routePoints ?? [])
            .Where(point => point is not null)
            .DistinctBy(point => (point.Lng, point.Lat))
            .Select(point => SlippyTileCalculator.WGS84ToTileIndex(point, zoom))
            .Distinct()
            .ToList();

    private static async Task<T> TimeResult<T>(Func<Task<T>> operation, Action<long> addMs)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            return await operation();
        }
        finally
        {
            addMs(stopwatch.ElapsedMilliseconds);
        }
    }

    private static async Task TimeVoid(Func<Task> operation, Action<long> addMs)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await operation();
        }
        finally
        {
            addMs(stopwatch.ElapsedMilliseconds);
        }
    }

    private sealed record CountryRelation(string OsmType, long OsmId, string? CountryCode);

    private sealed record CountryTotals(
        int FetchedRelations,
        int StoredCount,
        int FailedRelations,
        long OverpassFetchMs,
        long UpsertMs)
    {
        public CountryTotals()
            : this(0, 0, 0, 0, 0)
        {
        }

        public CountryTotals Add(CountryTotals other)
            => new(
                FetchedRelations + other.FetchedRelations,
                StoredCount + other.StoredCount,
                FailedRelations + other.FailedRelations,
                OverpassFetchMs + other.OverpassFetchMs,
                UpsertMs + other.UpsertMs);
    }
}
