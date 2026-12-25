using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Moq;
using Stigar.Api.Endpoints.Admin;
using Stigar.Api.Endpoints.AdminBoundaries;
using Stigar.Core.Services.Postgres.Admin;
using Stigar.Core.Geo;
using Stigar.Core.Models;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres.Spatial;
using Stigar.Core.Services.Postgres.Spatial.Ingestion;

namespace Stigar.Workers.Tests;

public class CountryBoundaryEndpointTests
{
    private const string AdminKey = "test-admin-key";

    [Fact]
    public async Task FetchCountries_MissingAdminKey_ReturnsUnauthorized()
    {
        var ingestion = new Mock<IOsmFeatureIngestionService>();
        var endpoint = CreateFetchCountries(ingestion.Object);

        var result = await endpoint.Handle(new DefaultHttpContext(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status401Unauthorized, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        ingestion.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FetchCountries_WithCountryCodes_DelegatesCountryDiscovery()
    {
        IReadOnlyList<string>? codes = null;
        var ingestion = new Mock<IOsmFeatureIngestionService>();
        ingestion
            .Setup(s => s.EnsureCountriesAsync(
                It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<IReadOnlyList<(string, long)>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>?, IReadOnlyList<(string, long)>?, CancellationToken>((value, _, _) => codes = value)
            .ReturnsAsync(new CountryIngestionResult(1, 1, 0, 1, 0));
        var endpoint = CreateFetchCountries(ingestion.Object);
        var context = CreateContext("?countryCodes=se", authenticated: true);

        var result = await endpoint.Handle(context, CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(["SE"], codes);
    }

    [Fact]
    public async Task FetchCountries_WithOsmIds_ParsesRelationIds()
    {
        IReadOnlyList<(string, long)>? ids = null;
        var ingestion = new Mock<IOsmFeatureIngestionService>();
        ingestion
            .Setup(s => s.EnsureCountriesAsync(
                It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<IReadOnlyList<(string, long)>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>?, IReadOnlyList<(string, long)>?, CancellationToken>((_, value, _) => ids = value)
            .ReturnsAsync(new CountryIngestionResult(1, 1, 0, 1, 0));
        var endpoint = CreateFetchCountries(ingestion.Object);

        var result = await endpoint.Handle(CreateContext("?osmIds=relation:14296", authenticated: true), CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(("relation", 14296L), Assert.Single(ids!));
    }

    [Fact]
    public async Task FetchCountries_InvalidOsmId_ReturnsBadRequest()
    {
        var ingestion = new Mock<IOsmFeatureIngestionService>();
        var endpoint = CreateFetchCountries(ingestion.Object);

        var result = await endpoint.Handle(CreateContext("?osmIds=relation:not-a-number", authenticated: true), CancellationToken.None);

        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        ingestion.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetAdminBoundaries_NormalRequest_EnsuresLevel2TileIngested()
    {
        var adminBoundaries = new Mock<IAdminBoundaryRepository>();
        adminBoundaries
            .Setup(r => r.GetByTile(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        IReadOnlyList<Coordinate>? points = null;
        var adminLevel = 0;
        var ingestion = new Mock<IOsmFeatureIngestionService>();
        ingestion
            .Setup(s => s.EnsureAdminBoundariesAsync(
                It.IsAny<IEnumerable<Coordinate>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Coordinate>, int, CancellationToken>((value, level, _) =>
            {
                points = value.ToList();
                adminLevel = level;
            })
            .ReturnsAsync(OsmIngestionResult.Empty);

        var endpoint = CreateGetAdminBoundaries(adminBoundaries.Object, ingestion.Object);

        var result = await endpoint.Handle(CreateContext(""), 32, 20, CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(2, adminLevel);
        Assert.NotNull(points);
        Assert.NotEmpty(points!);
        adminBoundaries.Verify(
            r => r.GetByTile(32, 20, 2, 6, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetAdminBoundaries_ForceRefreshWithoutAdminKey_ReturnsUnauthorized()
    {
        var adminBoundaries = new Mock<IAdminBoundaryRepository>();
        var ingestion = new Mock<IOsmFeatureIngestionService>();
        var endpoint = CreateGetAdminBoundaries(adminBoundaries.Object, ingestion.Object);

        var result = await endpoint.Handle(CreateContext("?forceRefresh=true"), 32, 20, CancellationToken.None);

        Assert.Equal(StatusCodes.Status401Unauthorized, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        ingestion.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetAdminBoundaries_ForceRefreshAuthorized_ClearsLevelMarkerAndRefetches()
    {
        var tileQueries = new Mock<IOsmTileQueryRepository>();
        var adminBoundaries = new Mock<IAdminBoundaryRepository>();
        adminBoundaries
            .Setup(r => r.GetByTile(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var forceRefresh = false;
        var ingestion = new Mock<IOsmFeatureIngestionService>();
        ingestion
            .Setup(s => s.EnsureAdminBoundariesAsync(
                It.IsAny<IEnumerable<Coordinate>>(),
                It.IsAny<int>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Coordinate>, int, bool, CancellationToken>((_, _, forced, _) => forceRefresh = forced)
            .ReturnsAsync(OsmIngestionResult.Empty);

        var endpoint = CreateGetAdminBoundaries(adminBoundaries.Object, ingestion.Object, tileQueries.Object);
        var context = CreateContext("?forceRefresh=true", authenticated: true);

        var result = await endpoint.Handle(context, 32, 20, CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.True(forceRefresh);
        tileQueries.Verify(
            r => r.Delete("adminBoundary:2", 6, 32, 20, It.IsAny<CancellationToken>()),
            Times.Once);
        // The legacy shared marker only belonged to level 4 and must not be cleared for level 2.
        tileQueries.Verify(
            r => r.Delete("adminBoundary", 6, 32, 20, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetAdminBoundaries_ForceRefreshLevel4_ClearsLegacySharedMarkerToo()
    {
        var tileQueries = new Mock<IOsmTileQueryRepository>();
        var adminBoundaries = new Mock<IAdminBoundaryRepository>();
        adminBoundaries
            .Setup(r => r.GetByTile(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var ingestion = new Mock<IOsmFeatureIngestionService>();
        ingestion
            .Setup(s => s.EnsureAdminBoundariesAsync(
                It.IsAny<IEnumerable<Coordinate>>(),
                It.IsAny<int>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(OsmIngestionResult.Empty);

        var endpoint = CreateGetAdminBoundaries(adminBoundaries.Object, ingestion.Object, tileQueries.Object);
        var context = CreateContext("?adminLevel=4&forceRefresh=true", authenticated: true);

        var result = await endpoint.Handle(context, 32, 20, CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        tileQueries.Verify(
            r => r.Delete("adminBoundary:4", 6, 32, 20, It.IsAny<CancellationToken>()),
            Times.Once);
        tileQueries.Verify(
            r => r.Delete("adminBoundary", 6, 32, 20, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(2, "adminBoundary:2")]
    [InlineData(4, "adminBoundary:4")]
    public void AdminBoundaryQueryKind_IsPerAdminLevel(int adminLevel, string expected)
    {
        Assert.Equal(expected, FeatureKinds.AdminBoundaryQueryKind(adminLevel));
    }

    [Fact]
    public async Task WipeEmptyAdminBoundaryMarkers_WithAdminLevel_DeletesOnlyThatLevel()
    {
        var queries = new Mock<IOsmFeatureAdminQueries>();
        queries.Setup(q => q.DeleteOsmTileQueriesAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(3);
        var endpoint = new WipeEmptyAdminBoundaryMarkers(
            queries.Object, CreateConfiguration(), NullLogger<WipeEmptyAdminBoundaryMarkers>.Instance);

        var result = await endpoint.Handle(CreateContext("?adminLevel=2", authenticated: true));

        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        queries.Verify(q => q.DeleteOsmTileQueriesAsync(2, It.IsAny<CancellationToken>()), Times.Once);
        queries.Verify(q => q.DeleteOsmTileQueriesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WipeEmptyAdminBoundaryMarkers_WithoutAdminLevel_DeletesAllMarkers()
    {
        var queries = new Mock<IOsmFeatureAdminQueries>();
        queries.Setup(q => q.DeleteOsmTileQueriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(5);
        var endpoint = new WipeEmptyAdminBoundaryMarkers(
            queries.Object, CreateConfiguration(), NullLogger<WipeEmptyAdminBoundaryMarkers>.Instance);

        var result = await endpoint.Handle(CreateContext("", authenticated: true));

        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        queries.Verify(q => q.DeleteOsmTileQueriesAsync(It.IsAny<CancellationToken>()), Times.Once);
        queries.Verify(q => q.DeleteOsmTileQueriesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WipeEmptyAdminBoundaryMarkers_InvalidAdminLevel_ReturnsBadRequest()
    {
        var queries = new Mock<IOsmFeatureAdminQueries>();
        var endpoint = new WipeEmptyAdminBoundaryMarkers(
            queries.Object, CreateConfiguration(), NullLogger<WipeEmptyAdminBoundaryMarkers>.Instance);

        var result = await endpoint.Handle(CreateContext("?adminLevel=abc", authenticated: true));

        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        queries.VerifyNoOtherCalls();
    }

    private static FetchCountries CreateFetchCountries(IOsmFeatureIngestionService ingestion)
        => new(ingestion, CreateConfiguration(), NullLogger<FetchCountries>.Instance);

    private static GetAdminBoundariesByGrid CreateGetAdminBoundaries(
        IAdminBoundaryRepository adminBoundaries,
        IOsmFeatureIngestionService ingestion,
        IOsmTileQueryRepository? tileQueries = null)
        => new(
            adminBoundaries,
            ingestion,
            tileQueries ?? Mock.Of<IOsmTileQueryRepository>(),
            CreateConfiguration());

    private static IConfiguration CreateConfiguration()
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AdminApiKey"] = AdminKey })
            .Build();

    private static DefaultHttpContext CreateContext(string query, bool authenticated = false)
    {
        var context = new DefaultHttpContext();
        if (!string.IsNullOrEmpty(query))
            context.Request.QueryString = new QueryString(query);
        if (authenticated)
            context.Request.Headers["x-admin-key"] = AdminKey;
        return context;
    }
}
