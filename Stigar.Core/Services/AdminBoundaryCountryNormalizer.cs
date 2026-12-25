using BAMCIS.GeoJSON;
using Stigar.Core.Models;

namespace Stigar.Core.Services;

/// <summary>
/// Normalizes OSM admin_level=2 relations into one country feature per ISO 3166-1 alpha-2 code:
/// drops relations that carry no country code (border relations such as "France - Monaco"),
/// keeps the largest geometry when several relations share a code (e.g. France + overseas
/// territories), and stamps the canonical <c>countryCode</c> property the frontend reads.
/// </summary>
public static class AdminBoundaryCountryNormalizer
{
    public const string CountryCodeProperty = "countryCode";

    private static readonly string[] CountryCodeKeys =
    [
        "ISO3166-1",
        "ISO3166-1:alpha2",
        "country_code_iso3166_1_alpha_2",
        CountryCodeProperty,
    ];

    /// <summary>Extracts the country code from a feature's OSM tags or stored properties.</summary>
    public static string? GetCountryCode(IDictionary<string, dynamic>? properties)
    {
        if (properties is null)
            return null;

        return FindCountryCode(properties.Select(kvp => new KeyValuePair<string, string?>(
            kvp.Key,
            kvp.Value?.ToString())));
    }

    /// <summary>Extracts the country code from lightweight Overpass tag dictionaries.</summary>
    public static string? GetCountryCode(IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null)
            return null;

        return FindCountryCode(tags.Select(kvp => new KeyValuePair<string, string?>(kvp.Key, kvp.Value)));
    }

    /// <summary>
    /// Filters out relations without a country code, writes <c>countryCode</c> onto each kept
    /// feature, and keeps the largest geometry per code.
    /// </summary>
    public static IReadOnlyList<Feature> NormalizeCountries(IEnumerable<Feature> features)
    {
        var kept = new Dictionary<string, (Feature Feature, int Size)>(StringComparer.OrdinalIgnoreCase);

        foreach (var feature in features)
        {
            var code = GetCountryCode(feature.Properties);
            if (string.IsNullOrWhiteSpace(code))
                continue;

            feature.Properties[CountryCodeProperty] = code;

            var size = EstimateGeometrySize(feature.Geometry);
            if (!kept.TryGetValue(code, out var existing) || size > existing.Size)
                kept[code] = (feature, size);
        }

        return kept.Values.Select(entry => entry.Feature).ToList();
    }

    /// <summary>Builds the stored feature for a country relation at admin level 2.</summary>
    public static StoredFeature ToStoredCountry(Feature feature, int storageZoom)
    {
        var stored = new StoredFeature(feature, FeatureKinds.AdminBoundary, storageZoom);
        stored.Properties["adminLevel"] = "2";
        var code = GetCountryCode(stored.Properties);
        if (!string.IsNullOrWhiteSpace(code))
            stored.Properties[CountryCodeProperty] = code;
        return stored;
    }

    private static string? FindCountryCode(IEnumerable<KeyValuePair<string, string?>> properties)
    {
        var values = properties.ToList();
        foreach (var key in CountryCodeKeys)
        {
            var match = values.FirstOrDefault(kvp =>
                string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase));
            var value = match.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(value))
                return value.ToUpperInvariant();
        }

        return null;
    }

    private static int EstimateGeometrySize(Geometry? geometry) => geometry switch
    {
        Polygon polygon => polygon.Coordinates.Sum(ring => ring.Coordinates.Count()),
        MultiPolygon multiPolygon => multiPolygon.Coordinates.Sum(
            polygon => polygon.Coordinates.Sum(ring => ring.Coordinates.Count())),
        _ => 0,
    };
}
