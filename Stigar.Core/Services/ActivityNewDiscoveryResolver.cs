using System.Globalization;
using BAMCIS.GeoJSON;
using Npgsql;
using Stigar.Core.Geo;
using Stigar.Core.Models;
using Stigar.Core.Services.Postgres.Spatial;
using Stigar.Core.Services.Shards;

namespace Stigar.Core.Services;

/// <summary>A peak discovered by an activity, with the resolved OSM name and elevation (either may be null).</summary>
public sealed record DiscoveredPeak(string PeakId, string? Name, float? Elevation);

/// <summary>A path visited for the first time by an activity; unnamed paths keep a null name, and the
/// geometry is the encoded Google polyline of the highway from the shard features (null when unresolvable).</summary>
public sealed record DiscoveredPath(string HighwayId, string? Name, string? Polyline);

/// <summary>An area entered for the first time by an activity, with the read-time resolved name and type.</summary>
public sealed record DiscoveredArea(string AreaId, string Name, string AreaType);

/// <summary>Per-activity new discoveries for one page of activities.</summary>
public sealed record ActivityNewDiscoveries(
    IReadOnlyList<DiscoveredPeak> Peaks,
    IReadOnlyList<DiscoveredPath> Paths,
    IReadOnlyList<DiscoveredArea> Areas);

/// <summary>
/// Resolves which peaks, paths and areas are "new" for each activity of a returned page,
/// following the read-time name resolution used by the sibling endpoints: peaks via
/// IPeakRepository OSM tags, paths via ShardFeatureClient shard name tags, areas via
/// protected areas ∪ admin boundaries ∪ synthesized country ids (GetVisitedAreas).
/// </summary>
public static class ActivityNewDiscoveryResolver
{
    /// <summary>
    /// Returns the new discoveries per activity id for the given page. Only activities with at
    /// least one discovery are present; callers supply an empty payload for the rest.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, ActivityNewDiscoveries>> ResolveAsync(
        NpgsqlDataSource dataSource,
        IPeakRepository peaksRepository,
        IProtectedAreaRepository protectedAreasRepository,
        IAdminBoundaryRepository adminBoundariesRepository,
        ShardFeatureClient shardFeatureClient,
        string userId,
        IReadOnlyList<string> pageActivityIds,
        CancellationToken cancellationToken = default)
    {
        if (pageActivityIds.Count == 0)
            return new Dictionary<string, ActivityNewDiscoveries>();

        var peakVisits = await ActivityFirstVisitQueries.GetPeakFirstVisitsAsync(
            dataSource, userId, pageActivityIds, cancellationToken);
        var areaVisits = await ActivityFirstVisitQueries.GetAreaFirstVisitsAsync(
            dataSource, userId, pageActivityIds, cancellationToken);
        var highwayVisits = await ActivityFirstVisitQueries.GetHighwayFirstVisitsAsync(
            dataSource, userId, pageActivityIds, cancellationToken);

        var peaks = await ResolvePeaksAsync(peaksRepository, peakVisits, cancellationToken);
        var areas = await ResolveAreasAsync(protectedAreasRepository, adminBoundariesRepository, areaVisits, cancellationToken);
        var paths = await ResolvePathsAsync(
            shardFeatureClient, dataSource, userId, pageActivityIds, highwayVisits, cancellationToken);

        var result = new Dictionary<string, ActivityNewDiscoveries>();
        foreach (var activityId in pageActivityIds)
        {
            var activityPeaks = peaks.Where(p => p.ActivityId == activityId).Select(p => p.Peak).ToList();
            var activityPaths = paths.Where(p => p.ActivityId == activityId).Select(p => p.Path).ToList();
            var activityAreas = areas.Where(a => a.ActivityId == activityId).Select(a => a.Area).ToList();
            if (activityPeaks.Count == 0 && activityPaths.Count == 0 && activityAreas.Count == 0)
                continue;

            result[activityId] = new ActivityNewDiscoveries(activityPeaks, activityPaths, activityAreas);
        }

        return result;
    }

    /// <summary>Peak name from the stored OSM tags; null when the peak is unnamed.</summary>
    public static string? ResolvePeakName(StoredFeature peak)
        => GetText(peak.Properties, "name");

    /// <summary>Peak elevation from the stored OSM tags ("ele", falling back to "elevation"); null when absent or unparsable.</summary>
    public static float? ParsePeakElevation(IDictionary<string, dynamic> properties)
    {
        var raw = GetText(properties, "ele") ?? GetText(properties, "elevation");
        return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var elevation)
            ? elevation
            : null;
    }

    /// <summary>
    /// Resolves an area's display name and wire type. Synthesized "country:XX" ids map to the
    /// ISO-2 English name and "country"; protected areas fall back to "protected_area" and admin
    /// boundaries to "region", exactly like GetVisitedAreas. Unresolvable ids return null so the
    /// caller can drop them and keep the wire areaType within the frozen contract.
    /// </summary>
    public static (string Name, string AreaType)? ResolveAreaNameType(
        string areaId,
        IReadOnlyDictionary<string, StoredFeature> protectedAreasById,
        IReadOnlyDictionary<string, StoredFeature> adminBoundariesById)
    {
        if (areaId.StartsWith("country:", StringComparison.OrdinalIgnoreCase))
        {
            var countryCode = areaId["country:".Length..].Trim().ToUpperInvariant();
            return (CountryNameFromIso2(countryCode), "country");
        }

        if (protectedAreasById.TryGetValue(areaId, out var protectedArea) ||
            protectedAreasById.TryGetValue(StoredFeature.NormalizeFeatureId(FeatureKinds.ProtectedArea, areaId), out protectedArea))
        {
            return (
                GetText(protectedArea.Properties, "name") ?? protectedArea.LogicalId,
                GetText(protectedArea.Properties, "areaType") ?? "protected_area");
        }

        if (adminBoundariesById.TryGetValue(areaId, out var adminBoundary))
        {
            return (GetText(adminBoundary.Properties, "name") ?? adminBoundary.LogicalId, "region");
        }

        // Unresolvable ids are excluded so the wire areaType stays within the frozen contract
        // (country | region | protected_area); GetVisitedAreas surfaces them as "unknown" instead.
        return null;
    }

    /// <summary>English display name for an ISO-2 country code; the uppercased code itself when unknown.</summary>
    public static string CountryNameFromIso2(string iso2)
    {
        try
        {
            return new RegionInfo(iso2).EnglishName;
        }
        catch
        {
            return iso2;
        }
    }

    /// <summary>
    /// Builds the highway id → name lookup from shard features. Highways present without a name
    /// tag map to null (unnamed paths are allowed); highways absent from the shards are not in
    /// the dictionary and fall back to null at the call site.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> PathNameLookupFromFeatures(IEnumerable<Feature> features)
    {
        var lookup = new Dictionary<string, string?>();
        foreach (var feature in features)
        {
            var osmId = GetText(feature.Properties, "osmId");
            if (osmId is null)
                continue;

            lookup[osmId] = GetText(feature.Properties, "name");
        }

        return lookup;
    }

    /// <summary>
    /// Builds the highway id → encoded polyline lookup from shard features, mirroring
    /// <see cref="PathNameLookupFromFeatures"/>. Highways whose feature has no line geometry
    /// map to null; highways absent from the shards are not in the dictionary and fall back
    /// to null at the call site.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> PathPolylineLookupFromFeatures(IEnumerable<Feature> features)
    {
        var lookup = new Dictionary<string, string?>();
        foreach (var feature in features)
        {
            var osmId = GetText(feature.Properties, "osmId");
            if (osmId is null)
                continue;

            lookup[osmId] = EncodePolylineFromGeometry(feature.Geometry);
        }

        return lookup;
    }

    /// <summary>
    /// Encodes a feature's line geometry as a Google polyline. MultiLineString parts are
    /// joined in order into one polyline; other geometry types (or no geometry) return null.
    /// </summary>
    public static string? EncodePolylineFromGeometry(Geometry? geometry)
        => geometry switch
        {
            LineString line => GeoSpatialFunctions.EncodePolyline(line.Coordinates.Select(ToCoordinate)),
            MultiLineString multiLine => GeoSpatialFunctions.EncodePolyline(
                multiLine.Coordinates.SelectMany(part => part.Coordinates).Select(ToCoordinate)),
            _ => null,
        };

    private static Coordinate ToCoordinate(Position position)
        => new(position.Longitude, position.Latitude);

    private static async Task<IReadOnlyList<(string ActivityId, DiscoveredPeak Peak)>> ResolvePeaksAsync(
        IPeakRepository peaksRepository,
        IReadOnlyList<EntityFirstVisit> peakVisits,
        CancellationToken cancellationToken)
    {
        if (peakVisits.Count == 0)
            return [];

        var peakGroups = peakVisits
            .GroupBy(visit => StoredFeature.NormalizeFeatureId(FeatureKinds.Peak, visit.EntityId))
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var lookupIds = peakGroups.Keys
            .SelectMany(id => new[] { id, StoredFeature.EnsurePrefixedFeatureId(FeatureKinds.Peak, id) })
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var peaks = await peaksRepository.GetByIds(lookupIds, cancellationToken);
        var byLogicalId = peaks.ToDictionary(peak => peak.LogicalId, peak => peak, StringComparer.OrdinalIgnoreCase);

        var result = new List<(string, DiscoveredPeak)>();
        foreach (var peak in peaks)
        {
            if (!peakGroups.TryGetValue(peak.LogicalId, out var visits))
                continue;

            var discovered = new DiscoveredPeak(
                peak.LogicalId,
                ResolvePeakName(peak),
                ParsePeakElevation(peak.Properties));
            result.AddRange(visits.Select(visit => (visit.FirstActivityId, discovered)));
        }

        return result;
    }

    private static async Task<IReadOnlyList<(string ActivityId, DiscoveredArea Area)>> ResolveAreasAsync(
        IProtectedAreaRepository protectedAreasRepository,
        IAdminBoundaryRepository adminBoundariesRepository,
        IReadOnlyList<EntityFirstVisit> areaVisits,
        CancellationToken cancellationToken)
    {
        if (areaVisits.Count == 0)
            return [];

        var rawAreaIds = areaVisits.Select(visit => visit.EntityId).Distinct(StringComparer.Ordinal).ToArray();

        var protectedLookupIds = rawAreaIds
            .Where(id => !id.StartsWith("country:", StringComparison.OrdinalIgnoreCase))
            .SelectMany(id => new[] {
                id,
                StoredFeature.NormalizeFeatureId(FeatureKinds.ProtectedArea, id),
                StoredFeature.EnsurePrefixedFeatureId(FeatureKinds.ProtectedArea, id)
            })
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var protectedAreas = await protectedAreasRepository.GetByIds(protectedLookupIds, cancellationToken);
        var protectedById = protectedAreas.ToDictionary(
            area => area.LogicalId, area => area, StringComparer.OrdinalIgnoreCase);

        var remainingIds = rawAreaIds
            .Where(id => !id.StartsWith("country:", StringComparison.OrdinalIgnoreCase) && !protectedById.ContainsKey(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var adminBoundaries = remainingIds.Length > 0
            ? await adminBoundariesRepository.GetByIds(remainingIds, cancellationToken)
            : Array.Empty<StoredFeature>();
        var adminById = adminBoundaries.ToDictionary(
            boundary => boundary.LogicalId, boundary => boundary, StringComparer.OrdinalIgnoreCase);

        var result = new List<(string, DiscoveredArea)>();
        foreach (var visit in areaVisits)
        {
            var resolved = ResolveAreaNameType(visit.EntityId, protectedById, adminById);
            if (resolved is null)
                continue;

            result.Add((visit.FirstActivityId, new DiscoveredArea(visit.EntityId, resolved.Value.Name, resolved.Value.AreaType)));
        }

        return result;
    }

    private static async Task<IReadOnlyList<(string ActivityId, DiscoveredPath Path)>> ResolvePathsAsync(
        ShardFeatureClient shardFeatureClient,
        NpgsqlDataSource dataSource,
        string userId,
        IReadOnlyList<string> pageActivityIds,
        IReadOnlyList<EntityFirstVisit> highwayVisits,
        CancellationToken cancellationToken)
    {
        if (highwayVisits.Count == 0)
            return [];

        var highwayIds = highwayVisits.Select(visit => visit.EntityId).Distinct(StringComparer.Ordinal).ToArray();
        var tileVisits = await ActivityFirstVisitQueries.GetHighwayTileVisitsAsync(
            dataSource, userId, pageActivityIds, highwayIds, cancellationToken);
        var tiles = tileVisits
            .Select(visit => (visit.TileX, visit.TileY))
            .Distinct()
            .ToList();

        var features = await shardFeatureClient.GetFeaturesForShards(tiles, cancellationToken);
        var namesById = PathNameLookupFromFeatures(features);
        var polylinesById = PathPolylineLookupFromFeatures(features);

        return highwayVisits
            .Select(visit => (visit.FirstActivityId, new DiscoveredPath(
                visit.EntityId,
                namesById.TryGetValue(visit.EntityId, out var name) ? name : null,
                polylinesById.TryGetValue(visit.EntityId, out var polyline) ? polyline : null)))
            .ToList();
    }

    private static string? GetText(IDictionary<string, dynamic> properties, string key)
        => properties.TryGetValue(key, out var value) && value is not null
            ? value.ToString()
            : null;
}
