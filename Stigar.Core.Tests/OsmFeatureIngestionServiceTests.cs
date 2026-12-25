using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stigar.Core.Geo;
using Stigar.Core.Models;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres.Spatial;
using Stigar.Core.Services.Postgres.Spatial.Ingestion;

namespace Stigar.Core.Tests;

public class OsmFeatureIngestionServiceTests
{
    [Fact]
    public async Task EnsurePeaksAsync_ExposesFetchUpsertAndTileDbTimings()
    {
        using var httpClient = new HttpClient(new DelayedPeakHandler());
        var overpass = new OverpassClient(httpClient, NullLogger<OverpassClient>.Instance);

        var tileQueries = new Mock<IOsmTileQueryRepository>();
        tileQueries
            .Setup(r => r.HasBeenQueried(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async () => { await Task.Delay(15); return false; });
        tileQueries
            .Setup(r => r.MarkQueried(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async () => await Task.Delay(15));

        var peaks = new Mock<IPeakRepository>();
        peaks
            .Setup(r => r.BulkUpsert(It.IsAny<IEnumerable<StoredFeature>>(), It.IsAny<CancellationToken>()))
            .Returns(async () => await Task.Delay(15));

        var service = new OsmFeatureIngestionService(
            overpass,
            tileQueries.Object,
            peaks.Object,
            Mock.Of<IProtectedAreaRepository>(),
            Mock.Of<IAdminBoundaryRepository>(),
            NullLogger<OsmFeatureIngestionService>.Instance);

        var result = await service.EnsurePeaksAsync([new Coordinate(-120.2, 38.5)]);

        Assert.Equal(1, result.TilesQueried);
        Assert.Equal(1, result.FeaturesFetched);
        Assert.Equal(1, result.FeaturesUpserted);
        Assert.True(result.OverpassFetchMs > 0, "Overpass fetch time should be captured.");
        Assert.True(result.UpsertMs > 0, "Upsert time should be captured.");
        Assert.True(result.TileDbMs > 0, "Tile-query time should be captured.");
    }

    [Fact]
    public async Task EnsureAdminBoundariesAsync_Level2_StoresCountryWithCodeAndMarksLevelSpecificKind()
    {
        var handler = new OverpassRouteHandler();
        using var httpClient = new HttpClient(handler);
        var overpass = new OverpassClient(httpClient, NullLogger<OverpassClient>.Instance);

        var tileQueries = new Mock<IOsmTileQueryRepository>();
        tileQueries
            .Setup(r => r.HasBeenQueried(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        tileQueries
            .Setup(r => r.MarkQueried(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        List<StoredFeature>? upserted = null;
        var adminBoundaries = new Mock<IAdminBoundaryRepository>();
        adminBoundaries
            .Setup(r => r.GetByIds(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        adminBoundaries
            .Setup(r => r.BulkUpsert(It.IsAny<IEnumerable<StoredFeature>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<StoredFeature>, CancellationToken>((features, _) =>
                upserted = (upserted ?? []).Concat(features).ToList())
            .Returns(Task.CompletedTask);

        var service = new OsmFeatureIngestionService(
            overpass,
            tileQueries.Object,
            Mock.Of<IPeakRepository>(),
            Mock.Of<IProtectedAreaRepository>(),
            adminBoundaries.Object,
            NullLogger<OsmFeatureIngestionService>.Instance);

        // A point inside the Sweden z6 tile (around 14E, 60N).
        var result = await service.EnsureAdminBoundariesAsync([new Coordinate(14.0, 60.0)], adminLevel: 2);

        Assert.Equal(1, result.TilesQueried);
        Assert.Equal(2, result.FeaturesUpserted);
        Assert.NotNull(upserted);
        var storedSweden = Assert.Single(upserted!, feature => Equals(feature.Properties["countryCode"], "SE"));
        Assert.Equal("2", storedSweden.Properties["adminLevel"]);
        var storedNorway = Assert.Single(upserted!, feature => Equals(feature.Properties["countryCode"], "NO"));
        Assert.Equal("2", storedNorway.Properties["adminLevel"]);

        var (tileX, tileY) = SlippyTileCalculator.WGS84ToTileIndex(new Coordinate(14.0, 60.0), 6);
        tileQueries.Verify(
            r => r.MarkQueried("adminBoundary:2", 6, tileX, tileY, It.IsAny<CancellationToken>()),
            Times.Once);
        tileQueries.Verify(
            r => r.MarkQueried("adminBoundary", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task EnsureAdminBoundariesAsync_Level4_HonorsLegacySharedMarker()
    {
        var handler = new CountingHandler();
        using var httpClient = new HttpClient(handler);
        var overpass = new OverpassClient(httpClient, NullLogger<OverpassClient>.Instance);

        var tileQueries = new Mock<IOsmTileQueryRepository>();
        tileQueries
            .Setup(r => r.HasBeenQueried("adminBoundary:4", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        tileQueries
            .Setup(r => r.HasBeenQueried("adminBoundary", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var adminBoundaries = new Mock<IAdminBoundaryRepository>();
        var service = new OsmFeatureIngestionService(
            overpass,
            tileQueries.Object,
            Mock.Of<IPeakRepository>(),
            Mock.Of<IProtectedAreaRepository>(),
            adminBoundaries.Object,
            NullLogger<OsmFeatureIngestionService>.Instance);

        var result = await service.EnsureAdminBoundariesAsync([new Coordinate(14.0, 60.0)], adminLevel: 4);

        Assert.Equal(0, result.TilesQueried);
        Assert.Equal(0, handler.CallCount);
        adminBoundaries.Verify(
            r => r.BulkUpsert(It.IsAny<IEnumerable<StoredFeature>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task EnsureCountriesAsync_WithCountryCode_DiscoversAndStoresCountry()
    {
        var handler = new OverpassRouteHandler();
        using var httpClient = new HttpClient(handler);
        var overpass = new OverpassClient(httpClient, NullLogger<OverpassClient>.Instance);

        var adminBoundaries = new Mock<IAdminBoundaryRepository>();
        adminBoundaries
            .Setup(r => r.GetByIds(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        List<StoredFeature>? upserted = null;
        adminBoundaries
            .Setup(r => r.BulkUpsert(It.IsAny<IEnumerable<StoredFeature>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<StoredFeature>, CancellationToken>((features, _) => upserted = features.ToList())
            .Returns(Task.CompletedTask);

        var service = CreateService(overpass, adminBoundaries);

        var result = await service.EnsureCountriesAsync(["se"], osmIds: null);

        Assert.Equal(1, result.Requested);
        Assert.Equal(1, result.Discovered);
        Assert.Equal(0, result.AlreadyStored);
        Assert.Equal(1, result.FeaturesUpserted);
        Assert.Equal(0, result.Failed);
        Assert.NotNull(upserted);
        var stored = Assert.Single(upserted!);
        Assert.Equal("SE", stored.Properties["countryCode"]);
        Assert.Equal("Sweden", stored.Properties["name"]);
        Assert.Contains("ISO3166-1", handler.LastDiscoveryQuery);
    }

    [Fact]
    public async Task EnsureCountriesAsync_WithoutFilters_FetchesOnlyMissingCountries()
    {
        var handler = new OverpassRouteHandler();
        using var httpClient = new HttpClient(handler);
        var overpass = new OverpassClient(httpClient, NullLogger<OverpassClient>.Instance);

        var adminBoundaries = new Mock<IAdminBoundaryRepository>();
        adminBoundaries
            .Setup(r => r.GetByIds(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> ids, CancellationToken _) =>
            {
                // Sweden already exists; Norway does not.
                if (!ids.Contains("adminBoundary:relation:1"))
                    return [];
                return
                [
                    new StoredFeature
                    {
                        Id = "adminBoundary:relation:1",
                        FeatureId = "relation:1",
                        Kind = FeatureKinds.AdminBoundary,
                        X = 0,
                        Y = 0,
                        Zoom = 6,
                        Geometry = new BAMCIS.GeoJSON.Point(new BAMCIS.GeoJSON.Position(14, 60)),
                        Properties = new Dictionary<string, dynamic>
                        {
                            ["osmType"] = "relation",
                            ["osmId"] = "1",
                        },
                    },
                ];
            });
        adminBoundaries
            .Setup(r => r.BulkUpsert(It.IsAny<IEnumerable<StoredFeature>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = CreateService(overpass, adminBoundaries);

        var result = await service.EnsureCountriesAsync(countryCodes: null, osmIds: null);

        Assert.Equal(2, result.Discovered);
        Assert.Equal(1, result.AlreadyStored);
        Assert.Equal(1, result.FeaturesUpserted);
        Assert.Equal(0, result.Failed);
        Assert.Contains("relation(id:2)", handler.LastGeometryQuery);
        Assert.DoesNotContain("relation(id:1)", handler.LastGeometryQuery);
    }

    [Fact]
    public async Task EnsureCountriesAsync_ForceRefetchNormalizesAllRelationsSharingCode()
    {
        // France is stored as several admin_level=2 relations (mainland + overseas). A
        // force-refetch must still normalize them as one country unit and keep one row.
        var handler = new MultiRelationCountryHandler();
        using var httpClient = new HttpClient(handler);
        var overpass = new OverpassClient(httpClient, NullLogger<OverpassClient>.Instance);

        var adminBoundaries = new Mock<IAdminBoundaryRepository>();
        adminBoundaries
            .Setup(r => r.GetByIds(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        List<StoredFeature>? upserted = null;
        adminBoundaries
            .Setup(r => r.BulkUpsert(It.IsAny<IEnumerable<StoredFeature>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<StoredFeature>, CancellationToken>((features, _) =>
                upserted = (upserted ?? []).Concat(features).ToList())
            .Returns(Task.CompletedTask);

        var service = CreateService(overpass, adminBoundaries);

        var result = await service.EnsureCountriesAsync(["FR"], osmIds: null);

        Assert.Equal(1, result.Requested);
        Assert.Equal(2, result.Discovered);
        Assert.Equal(1, result.FeaturesUpserted);
        Assert.Equal(0, result.Failed);
        Assert.NotNull(upserted);
        var stored = Assert.Single(upserted!);
        Assert.Equal("FR", stored.Properties["countryCode"]);
        // The larger geometry (relation 11) wins over the tiny overseas territory.
        Assert.Equal("relation:11", stored.FeatureId);
        // Each relation is fetched in its own request (large countries timeout in batches).
        Assert.Equal(2, handler.GeometryRequests);
    }

    [Fact]
    public async Task EnsureCountriesAsync_PartialCountryUnit_DoesNotStoreSmallerRelation()
    {
        // One of the two France relations fails to fetch; storing the smaller overseas
        // relation alone would mark FR present and hide the missing mainland geometry.
        var handler = new PartialMultiRelationHandler();
        using var httpClient = new HttpClient(handler);
        var overpass = new OverpassClient(httpClient, NullLogger<OverpassClient>.Instance);

        var adminBoundaries = new Mock<IAdminBoundaryRepository>();
        adminBoundaries
            .Setup(r => r.GetByIds(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        adminBoundaries
            .Setup(r => r.BulkUpsert(It.IsAny<IEnumerable<StoredFeature>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = CreateService(overpass, adminBoundaries);

        var result = await service.EnsureCountriesAsync(["FR"], osmIds: null);

        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.FeaturesUpserted);
        adminBoundaries.Verify(
            r => r.BulkUpsert(It.IsAny<IEnumerable<StoredFeature>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task EnsureCountriesAsync_WhenFetchReturnsNothing_ReportsFailure()
    {
        var handler = new EmptyGeometryHandler();
        using var httpClient = new HttpClient(handler);
        var overpass = new OverpassClient(httpClient, NullLogger<OverpassClient>.Instance);

        var adminBoundaries = new Mock<IAdminBoundaryRepository>();
        adminBoundaries
            .Setup(r => r.GetByIds(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var service = CreateService(overpass, adminBoundaries);

        var result = await service.EnsureCountriesAsync(null, osmIds: [("relation", 999)]);

        Assert.Equal(1, result.Requested);
        Assert.Equal(0, result.FeaturesUpserted);
        Assert.Equal(1, result.Failed);
    }

    private static OsmFeatureIngestionService CreateService(
        OverpassClient overpass,
        Mock<IAdminBoundaryRepository> adminBoundaries)
        => new(
            overpass,
            Mock.Of<IOsmTileQueryRepository>(),
            Mock.Of<IPeakRepository>(),
            Mock.Of<IProtectedAreaRepository>(),
            adminBoundaries.Object,
            NullLogger<OsmFeatureIngestionService>.Instance);

    private sealed class DelayedPeakHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(25, cancellationToken);
            const string json = """
                {"elements":[{"id":1,"lat":38.5,"lon":-120.2,"tags":{"name":"Test Peak","ele":"1000"}}]}
                """;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>
    /// Answers the tags-only discovery query and the geometry-by-id query for two countries
    /// (Sweden relation 1, Norway relation 2).
    /// </summary>
    private sealed class OverpassRouteHandler : HttpMessageHandler
    {
        public string LastDiscoveryQuery { get; private set; } = string.Empty;
        public string LastGeometryQuery { get; private set; } = string.Empty;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = Uri.UnescapeDataString(request.RequestUri?.Query ?? string.Empty);
            string json;
            if (query.Contains("out tags", StringComparison.Ordinal))
            {
                LastDiscoveryQuery = query;
                json = """
                    {"elements":[
                      {"type":"relation","id":1,"tags":{"name":"Sweden","ISO3166-1:alpha2":"SE"}},
                      {"type":"relation","id":2,"tags":{"name":"Norway","ISO3166-1:alpha2":"NO"}}
                    ]}
                    """;
            }
            else
            {
                LastGeometryQuery = query;
                var ids = new List<long>();
                var idMatch = Regex.Match(query, @"relation\(id:([0-9,]+)\)");
                if (idMatch.Success)
                {
                    ids.AddRange(idMatch.Groups[1].Value
                        .Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(value => long.Parse(value)));
                }
                var elements = new List<object>();
                if (ids.Contains(1))
                    elements.Add(RelationGeometry(1, "Sweden", "SE"));
                if (ids.Contains(2))
                    elements.Add(RelationGeometry(2, "Norway", "NO"));
                json = JsonSerializer.Serialize(new { elements });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }

        private static object RelationGeometry(long id, string name, string code) => new
        {
            type = "relation",
            id,
            members = new[]
            {
                new
                {
                    role = "outer",
                    geometry = new[]
                    {
                        new { lat = 55.0, lon = 10.0 },
                        new { lat = 55.0, lon = 24.0 },
                        new { lat = 69.0, lon = 24.0 },
                        new { lat = 69.0, lon = 10.0 },
                        new { lat = 55.0, lon = 10.0 },
                    },
                },
            },
            tags = new Dictionary<string, string>
            {
                ["name"] = name,
                ["ISO3166-1:alpha2"] = code,
                ["boundary"] = "administrative",
                ["admin_level"] = "2",
            },
        };
    }

    /// <summary>
    /// Discovery returns two France relations sharing ISO code FR; the geometry request for
    /// relation 11 fails, so the unit is incomplete.
    /// </summary>
    private sealed class PartialMultiRelationHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = Uri.UnescapeDataString(request.RequestUri?.Query ?? string.Empty);
            if (query.Contains("out tags", StringComparison.Ordinal))
            {
                const string discovery = """
                    {"elements":[
                      {"type":"relation","id":11,"tags":{"name":"France","ISO3166-1:alpha2":"FR"}},
                      {"type":"relation","id":12,"tags":{"name":"French Guiana","ISO3166-1:alpha2":"FR"}}
                    ]}
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(discovery, Encoding.UTF8, "application/json")
                });
            }

            if (query.Contains("relation(id:11)", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {"elements":[{"type":"relation","id":12,"members":[{"role":"outer","geometry":[
                      {"lat":3.0,"lon":-53.0},{"lat":3.0,"lon":-52.0},{"lat":4.0,"lon":-52.0},
                      {"lat":4.0,"lon":-53.0},{"lat":3.0,"lon":-53.0}]}],
                      "tags":{"name":"French Guiana","ISO3166-1:alpha2":"FR","boundary":"administrative","admin_level":"2"}}]}
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
            return Task.FromResult(response);
        }
    }

    private sealed class EmptyGeometryHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"elements":[]}""", Encoding.UTF8, "application/json")
            });
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"elements":[]}""", Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>
    /// Discovery returns two France relations sharing ISO code FR (mainland + overseas); geometry
    /// requests return both relations with different geometry sizes.
    /// </summary>
    private sealed class MultiRelationCountryHandler : HttpMessageHandler
    {
        public int GeometryRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = Uri.UnescapeDataString(request.RequestUri?.Query ?? string.Empty);
            string json;
            if (query.Contains("out tags", StringComparison.Ordinal))
            {
                json = """
                    {"elements":[
                      {"type":"relation","id":11,"tags":{"name":"France","ISO3166-1:alpha2":"FR"}},
                      {"type":"relation","id":12,"tags":{"name":"French Guiana","ISO3166-1:alpha2":"FR"}}
                    ]}
                    """;
            }
            else
            {
                GeometryRequests++;
                var ids = new List<long>();
                var idMatch = Regex.Match(query, @"relation\(id:([0-9,]+)\)");
                if (idMatch.Success)
                {
                    ids.AddRange(idMatch.Groups[1].Value
                        .Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(value => long.Parse(value)));
                }
                var elements = new List<object>();
                if (ids.Contains(11))
                    elements.Add(RelationGeometry(11, "France", "FR", isLarge: true));
                if (ids.Contains(12))
                    elements.Add(RelationGeometry(12, "French Guiana", "FR", isLarge: false));
                json = JsonSerializer.Serialize(new { elements });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }

        private static object RelationGeometry(long id, string name, string code, bool isLarge) => new
        {
            type = "relation",
            id,
            members = new[]
            {
                new
                {
                    role = "outer",
                    geometry = isLarge
                        ? new[]
                        {
                            new { lat = 42.0, lon = -5.0 },
                            new { lat = 42.0, lon = 10.0 },
                            new { lat = 51.0, lon = 10.0 },
                            new { lat = 51.0, lon = 2.0 },
                            new { lat = 47.0, lon = -2.0 },
                            new { lat = 42.0, lon = -5.0 },
                        }
                        : new[]
                        {
                            new { lat = 3.0, lon = -53.0 },
                            new { lat = 3.0, lon = -52.0 },
                            new { lat = 4.0, lon = -52.0 },
                            new { lat = 4.0, lon = -53.0 },
                            new { lat = 3.0, lon = -53.0 },
                        },
                },
            },
            tags = new Dictionary<string, string>
            {
                ["name"] = name,
                ["ISO3166-1:alpha2"] = code,
                ["boundary"] = "administrative",
                ["admin_level"] = "2",
            },
        };
    }
}
