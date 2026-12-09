using BAMCIS.GeoJSON;
using Stigar.Core.Geo;
using Stigar.Core.Models;
using Stigar.Core.Services;

namespace Stigar.Core.Tests;

/// <summary>
/// Covers the pure name/type resolution helpers of the new-discovery pipeline. The SQL
/// attribution half lives in Postgres/ActivityFirstVisitQueriesTests against real PostGIS.
/// </summary>
public sealed class ActivityNewDiscoveryResolverTests
{
    [Fact]
    public void ParsePeakElevation_ReadsEleAndElevationTags()
    {
        Assert.Equal(2469f, ActivityNewDiscoveryResolver.ParsePeakElevation(
            new Dictionary<string, dynamic> { ["ele"] = "2469" }));
        Assert.Equal(1234.5f, ActivityNewDiscoveryResolver.ParsePeakElevation(
            new Dictionary<string, dynamic> { ["elevation"] = "1234.5" }));
        Assert.Null(ActivityNewDiscoveryResolver.ParsePeakElevation(
            new Dictionary<string, dynamic> { ["ele"] = "not-a-number" }));
        Assert.Null(ActivityNewDiscoveryResolver.ParsePeakElevation(
            new Dictionary<string, dynamic>()));
    }

    [Fact]
    public void ResolvePeakName_NullWhenUnnamed()
    {
        var named = Feature(peakName: "Galdhøpiggen");
        var unnamed = Feature(peakName: null);

        Assert.Equal("Galdhøpiggen", ActivityNewDiscoveryResolver.ResolvePeakName(named));
        Assert.Null(ActivityNewDiscoveryResolver.ResolvePeakName(unnamed));
    }

    [Fact]
    public void ResolveAreaNameType_ResolvesCountryProtectedAndRegion()
    {
        var protectedArea = Feature(null, new Dictionary<string, dynamic> { ["name"] = "Sarek" }, featureId: "Sarek");
        var nationalPark = Feature(null, new Dictionary<string, dynamic>
        {
            ["name"] = "Fulufjället",
            ["areaType"] = "national_park"
        }, featureId: "Fulufjället");
        var region = Feature(null, new Dictionary<string, dynamic> { ["name"] = "Jämtland" }, featureId: "Jämtland");

        var protectedById = new Dictionary<string, StoredFeature>(StringComparer.OrdinalIgnoreCase)
        {
            ["Sarek"] = protectedArea,
            ["Fulufjället"] = nationalPark,
        };
        var adminById = new Dictionary<string, StoredFeature>(StringComparer.OrdinalIgnoreCase)
        {
            ["Jämtland"] = region,
        };

        var country = ActivityNewDiscoveryResolver.ResolveAreaNameType("country:se", protectedById, adminById);
        Assert.Equal(("Sweden", "country"), country);

        var protectedResolved = ActivityNewDiscoveryResolver.ResolveAreaNameType("protectedArea:Sarek", protectedById, adminById);
        Assert.Equal(("Sarek", "protected_area"), protectedResolved);

        var parkResolved = ActivityNewDiscoveryResolver.ResolveAreaNameType("Fulufjället", protectedById, adminById);
        Assert.Equal(("Fulufjället", "national_park"), parkResolved);

        var regionResolved = ActivityNewDiscoveryResolver.ResolveAreaNameType("Jämtland", protectedById, adminById);
        Assert.Equal(("Jämtland", "region"), regionResolved);

        Assert.Null(ActivityNewDiscoveryResolver.ResolveAreaNameType("missing:area", protectedById, adminById));
    }

    [Fact]
    public void ResolveAreaNameType_UnnamedFeaturesFallBackToLogicalId()
    {
        var unnamed = Feature(null, new Dictionary<string, dynamic>(), featureId: "unnamed");
        var protectedById = new Dictionary<string, StoredFeature>(StringComparer.OrdinalIgnoreCase)
        {
            ["unnamed"] = unnamed,
        };

        var resolved = ActivityNewDiscoveryResolver.ResolveAreaNameType("protectedArea:unnamed", protectedById, new Dictionary<string, StoredFeature>());
        Assert.NotNull(resolved);
        Assert.Equal(("unnamed", "protected_area"), resolved);
    }

    [Fact]
    public void CountryNameFromIso2_FallsBackToInputCodeWhenUnknown()
    {
        // The call site uppercases before resolving, mirroring GetVisitedAreas' GetCountryName.
        Assert.Equal("Sweden", ActivityNewDiscoveryResolver.CountryNameFromIso2("SE"));
        Assert.Equal("zz", ActivityNewDiscoveryResolver.CountryNameFromIso2("zz"));
    }

    [Fact]
    public void PathNameLookupFromFeatures_MapsOsmIdToNameAndNullForUnnamed()
    {
        var named = PathFeature("way/10", "Kungsleden");
        var unnamed = PathFeature("way/20", null);
        var withoutOsmId = PathFeature(null, "Ignored");

        var lookup = ActivityNewDiscoveryResolver.PathNameLookupFromFeatures([named, unnamed, withoutOsmId]);

        Assert.Equal("Kungsleden", lookup["way/10"]);
        Assert.Null(lookup["way/20"]);
        Assert.False(lookup.ContainsKey("way/30"));
        Assert.Equal(2, lookup.Count);
    }

    [Fact]
    public void PathPolylineLookupFromFeatures_EncodesLineGeometryAsGooglePolyline()
    {
        var line = PathFeature("way/10", "Kungsleden", new LineString(
            [new Position(-120.2, 38.5), new Position(-120.95, 40.7)]));

        var lookup = ActivityNewDiscoveryResolver.PathPolylineLookupFromFeatures([line]);

        // First two points of the canonical Google polyline example: (38.5, -120.2), (40.7, -120.95).
        Assert.Equal("_p~iF~ps|U_ulLnnqC", lookup["way/10"]);
    }

    [Fact]
    public void PathPolylineLookupFromFeatures_NullForNonLineGeometryAndMissingFeatures()
    {
        // Point geometry cannot be rendered as a path; the wire contract emits null.
        var point = PathFeature("way/20", null);

        var lookup = ActivityNewDiscoveryResolver.PathPolylineLookupFromFeatures([point]);

        Assert.Null(lookup["way/20"]);
        Assert.False(lookup.ContainsKey("way/30"));
    }

    [Fact]
    public void PathPolylineLookupFromFeatures_JoinsMultiLineStringPartsInOrder()
    {
        var multiLine = PathFeature("way/40", null, new MultiLineString(
        [
            new LineString([new Position(0, 0), new Position(1, 1)]),
            new LineString([new Position(2, 2), new Position(3, 3)]),
        ]));

        var lookup = ActivityNewDiscoveryResolver.PathPolylineLookupFromFeatures([multiLine]);

        var decoded = GeoSpatialFunctions.DecodePolyline(lookup["way/40"]).ToArray();
        Assert.Equal(4, decoded.Length);
        Assert.Equal(0, decoded[0].Lng, 5);
        Assert.Equal(0, decoded[0].Lat, 5);
        Assert.Equal(3, decoded[^1].Lng, 5);
        Assert.Equal(3, decoded[^1].Lat, 5);
    }

    private static StoredFeature Feature(string? peakName, Dictionary<string, dynamic>? properties = null, string? featureId = null)
    {
        properties ??= [];
        if (peakName is not null)
            properties["name"] = peakName;

        return new StoredFeature
        {
            Id = $"peak:{featureId ?? peakName}",
            FeatureId = featureId ?? peakName ?? "feature",
            Kind = Stigar.Core.Services.FeatureKinds.Peak,
            X = 1,
            Y = 2,
            Zoom = 11,
            Geometry = new Point(new Position(0, 0)),
            Properties = properties,
        };
    }

    private static Feature PathFeature(string? osmId, string? name, Geometry? geometry = null)
    {
        var properties = new Dictionary<string, dynamic>();
        if (osmId is not null)
            properties["osmId"] = osmId;
        if (name is not null)
            properties["name"] = name;

        return new Feature(geometry ?? new Point(new Position(0, 0)), properties, null, new FeatureId(osmId ?? "no-osm-id"));
    }
}
