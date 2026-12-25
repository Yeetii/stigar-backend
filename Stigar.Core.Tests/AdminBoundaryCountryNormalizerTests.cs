using BAMCIS.GeoJSON;
using Stigar.Core.Models;
using Stigar.Core.Services;

namespace Stigar.Core.Tests;

public class AdminBoundaryCountryNormalizerTests
{
    [Fact]
    public void NormalizeCountries_DropsFeaturesWithoutCountryCode()
    {
        var withCode = CreateFeature("relation:1", CreateSquare(10, 10, 11, 11), new Dictionary<string, dynamic>
        {
            ["ISO3166-1:alpha2"] = "SE",
        });
        var borderRelation = CreateFeature("relation:2", CreateSquare(11, 11, 12, 12), new Dictionary<string, dynamic>
        {
            ["name"] = "Sweden - Norway",
        });

        var result = AdminBoundaryCountryNormalizer.NormalizeCountries([withCode, borderRelation]);

        var kept = Assert.Single(result);
        Assert.Equal("relation:1", kept.Id.Value);
    }

    [Theory]
    [InlineData("ISO3166-1:alpha2")]
    [InlineData("ISO3166-1")]
    [InlineData("country_code_iso3166_1_alpha_2")]
    public void NormalizeCountries_StampsCountryCodeFromOsmTagVariants(string tagKey)
    {
        var feature = CreateFeature("relation:1", CreateSquare(10, 10, 11, 11), new Dictionary<string, dynamic>
        {
            [tagKey] = "se",
        });

        var result = AdminBoundaryCountryNormalizer.NormalizeCountries([feature]);

        var kept = Assert.Single(result);
        Assert.Equal("SE", kept.Properties["countryCode"]);
    }

    [Fact]
    public void NormalizeCountries_KeepsLargestGeometryPerCountryCode()
    {
        var small = CreateFeature("relation:1", CreateSquare(10, 10, 11, 11), new Dictionary<string, dynamic>
        {
            ["ISO3166-1:alpha2"] = "FR",
        });
        // Larger ring (more positions) so the geometry-size heuristic prefers it.
        var large = CreateFeature("relation:2", CreateSquare(10, 10, 20, 20, extraPoints: 4), new Dictionary<string, dynamic>
        {
            ["ISO3166-1:alpha2"] = "FR",
        });

        var result = AdminBoundaryCountryNormalizer.NormalizeCountries([small, large]);

        var kept = Assert.Single(result);
        Assert.Equal("relation:2", kept.Id.Value);
    }

    [Fact]
    public void ToStoredCountry_SetsAdminLevelAndCountryCode()
    {
        var feature = CreateFeature("relation:14296", CreateSquare(10, 55, 24, 69), new Dictionary<string, dynamic>
        {
            ["ISO3166-1:alpha2"] = "SE",
            ["name"] = "Sweden",
        });

        var stored = AdminBoundaryCountryNormalizer.ToStoredCountry(feature, storageZoom: 6);

        Assert.Equal($"{FeatureKinds.AdminBoundary}:relation:14296", stored.Id);
        Assert.Equal("2", stored.Properties["adminLevel"]);
        Assert.Equal("SE", stored.Properties["countryCode"]);
    }

    [Fact]
    public void GetCountryCode_ReadsStoredPropertiesCaseInsensitively()
    {
        var properties = new Dictionary<string, dynamic>
        {
            ["iso3166-1:alpha2"] = "no",
        };

        Assert.Equal("NO", AdminBoundaryCountryNormalizer.GetCountryCode(properties));
    }

    private static Feature CreateFeature(
        string id,
        Geometry geometry,
        IDictionary<string, dynamic> properties)
        => new(geometry, properties, null, new FeatureId(id));

    private static Polygon CreateSquare(double minLng, double minLat, double maxLng, double maxLat, int extraPoints = 0)
    {
        var positions = new List<Position>
        {
            new(minLng, minLat),
            new(maxLng, minLat),
        };
        for (var i = 1; i <= extraPoints; i++)
        {
            var lng = minLng + (maxLng - minLng) * i / (extraPoints + 1);
            positions.Add(new Position(lng, minLat));
        }
        positions.Add(new Position(maxLng, maxLat));
        positions.Add(new Position(minLng, maxLat));
        positions.Add(new Position(minLng, minLat));
        return new Polygon([new LinearRing(positions, null)], null);
    }
}
