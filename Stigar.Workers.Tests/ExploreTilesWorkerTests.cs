using System.Text.Json;
using BAMCIS.GeoJSON;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stigar.Core.Geo;
using Stigar.Core.Jobs;
using Stigar.Core.Models;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres;

namespace Stigar.Workers.Tests;

public class ExploreTilesWorkerTests
{
    private const string ActivityId = "activity-1";
    private const string UserId = "user-1";
    private const long Epoch = 7;
    private const int Z14 = 14;
    private const int Z17 = 17;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void JobContract_HasExactlyOneWorkerImplementationForAutoRegistration()
    {
        var implementations = typeof(ExploreTilesWorker).Assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(IExploreTilesJob).IsAssignableFrom(type))
            .ToList();

        Assert.Single(implementations);
        Assert.Equal(typeof(ExploreTilesWorker), implementations[0]);
    }

    [Fact]
    public async Task ExecuteAsync_ComputesBothZoomsDiffsVisitsAndRebuildsPayloads()
    {
        var polyline = CreatePolyline();
        var z17Keys = ExploreTileCalculator.ComputePackedKeys(polyline, Z17);
        var z14Keys = ExploreTileCalculator.RollUpToZ14(z17Keys);
        Assert.NotEmpty(z17Keys);
        Assert.NotEmpty(z14Keys);

        var staleZ17 = ExploreTileCalculator.Pack(200, 200, Z17);
        var staleZ14 = ExploreTileCalculator.Pack(25, 25, Z14);
        IReadOnlyList<long> staleZ17Keys = [staleZ17];
        IReadOnlyList<long> staleZ14Keys = [staleZ14];
        var (worker, activities, tiles, _) = CreateWorker(
            polyline,
            z17Old: [staleZ17],
            z14Old: [staleZ14],
            userTiles: [(7, 9)]);

        await worker.ExecuteAsync(ActivityIdJob.From(ActivityId, Epoch), CancellationToken.None);

        tiles.Verify(t => t.GetActivityKeysAsync(ActivityId, Z17, It.IsAny<CancellationToken>()), Times.Once);
        tiles.Verify(t => t.GetActivityKeysAsync(ActivityId, Z14, It.IsAny<CancellationToken>()), Times.Once);

        tiles.Verify(t => t.IncrementVisitsAsync(
            UserId, Z17,
            It.Is<IReadOnlyList<(int x, int y)>>(cells => SameCells(cells, z17Keys, Z17)),
            ActivityId, It.IsAny<CancellationToken>()), Times.Once);
        tiles.Verify(t => t.IncrementVisitsAsync(
            UserId, Z14,
            It.Is<IReadOnlyList<(int x, int y)>>(cells => SameCells(cells, z14Keys, Z14)),
            ActivityId, It.IsAny<CancellationToken>()), Times.Once);
        tiles.Verify(t => t.DecrementVisitsAsync(
            UserId, Z17,
            It.Is<IReadOnlyList<(int x, int y)>>(cells => SameCells(cells, staleZ17Keys, Z17)),
            It.IsAny<CancellationToken>()), Times.Once);
        tiles.Verify(t => t.DecrementVisitsAsync(
            UserId, Z14,
            It.Is<IReadOnlyList<(int x, int y)>>(cells => SameCells(cells, staleZ14Keys, Z14)),
            It.IsAny<CancellationToken>()), Times.Once);

        tiles.Verify(t => t.ReplaceActivityKeysAsync(
            ActivityId, UserId, Z17,
            It.Is<IReadOnlyList<long>>(keys => keys.SequenceEqual(z17Keys)),
            It.IsAny<CancellationToken>()), Times.Once);
        tiles.Verify(t => t.ReplaceActivityKeysAsync(
            ActivityId, UserId, Z14,
            It.Is<IReadOnlyList<long>>(keys => keys.SequenceEqual(z14Keys)),
            It.IsAny<CancellationToken>()), Times.Once);

        var expectedJson = JsonSerializer.Serialize(ExplorePayloadBuilder.Build([(7, 9)]), WebJson);
        foreach (var zoom in new[] { Z17, Z14 })
        {
            tiles.Verify(t => t.GetUserTilesAsync(UserId, zoom, It.IsAny<CancellationToken>()), Times.Once);
            tiles.Verify(t => t.UpsertPayloadAsync(UserId, zoom, expectedJson, It.IsAny<CancellationToken>()), Times.Once);
        }

        activities.Verify(a => a.UpdateProcessingStatus(
            ActivityId,
            It.Is<ActivityProcessingStatus?>(status => status != null
                && status.ExploreTilesEpoch == Epoch
                && status.ExploreTilesDoneAtUtc.HasValue
                && status.EnqueuedAtUtc == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_WhenKeysAreUnchanged_OnlyRebuildsPayloads()
    {
        var polyline = CreatePolyline();
        var z17Keys = ExploreTileCalculator.ComputePackedKeys(polyline, Z17);
        var z14Keys = ExploreTileCalculator.RollUpToZ14(z17Keys);
        var (worker, _, tiles, _) = CreateWorker(
            polyline,
            z17Old: z17Keys,
            z14Old: z14Keys,
            userTiles: [(7, 9)]);

        await worker.ExecuteAsync(ActivityIdJob.From(ActivityId, Epoch), CancellationToken.None);

        tiles.Verify(t => t.IncrementVisitsAsync(
            It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<(int x, int y)>>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        tiles.Verify(t => t.DecrementVisitsAsync(
            It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<(int x, int y)>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        tiles.Verify(t => t.ReplaceActivityKeysAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<IReadOnlyList<long>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        tiles.Verify(t => t.UpsertPayloadAsync(
            It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ExecuteAsync_WhenRepositoryFails_RethrowsAndDoesNotStampCompletion()
    {
        var (worker, activities, tiles, _) = CreateWorker(CreatePolyline());
        tiles.Setup(t => t.GetActivityKeysAsync(ActivityId, Z17, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.ExecuteAsync(ActivityIdJob.From(ActivityId, Epoch), CancellationToken.None));

        tiles.Verify(t => t.ReplaceActivityKeysAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<IReadOnlyList<long>>(), It.IsAny<CancellationToken>()), Times.Never);
        tiles.Verify(t => t.UpsertPayloadAsync(
            It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        activities.Verify(a => a.UpdateProcessingStatus(
            It.IsAny<string>(), It.IsAny<ActivityProcessingStatus?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static string CreatePolyline() => GeoSpatialFunctions.EncodePolyline(
    [
        new Coordinate(10.0, 50.0),
        new Coordinate(10.008, 50.004),
    ])!;

    private static bool SameCells(IReadOnlyList<(int x, int y)> actual, IReadOnlyList<long> keys, int zoom)
        => actual.Select(cell => ExploreTileCalculator.Pack(cell.x, cell.y, zoom))
            .OrderBy(key => key)
            .SequenceEqual(keys.OrderBy(key => key));

    private static (
        ExploreTilesWorker Worker,
        Mock<IActivityRepository> Activities,
        Mock<IExploreTileRepository> Tiles,
        Mock<IUserRepository> Users) CreateWorker(
            string polyline,
            IReadOnlyList<long>? z17Old = null,
            IReadOnlyList<long>? z14Old = null,
            IReadOnlyList<(int x, int y)>? userTiles = null)
    {
        var activity = new Activity
        {
            Id = ActivityId,
            UserId = UserId,
            Name = "Test Activity",
            SportType = SportTypes.RUN,
            StartDate = DateTime.UtcNow,
            StartDateLocal = DateTime.UtcNow,
            Polyline = polyline,
            ProcessingStatus = new ActivityProcessingStatus
            {
                EnqueuedAtUtc = DateTime.UtcNow.AddMinutes(-1),
            },
        };

        var activities = new Mock<IActivityRepository>();
        activities.Setup(r => r.GetById(ActivityId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(activity);

        var tiles = new Mock<IExploreTileRepository>();
        tiles.Setup(r => r.GetActivityKeysAsync(ActivityId, Z17, It.IsAny<CancellationToken>()))
            .ReturnsAsync(z17Old ?? []);
        tiles.Setup(r => r.GetActivityKeysAsync(ActivityId, Z14, It.IsAny<CancellationToken>()))
            .ReturnsAsync(z14Old ?? []);
        tiles.Setup(r => r.GetUserTilesAsync(UserId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(userTiles ?? []);

        var users = new Mock<IUserRepository>();
        users.Setup(r => r.GetById(UserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new User
            {
                Id = UserId,
                SyncStatus = UserSyncStatusService.CreateDefaultStatus(),
            });

        var sync = new UserSyncStatusService(users.Object, activities.Object);
        var worker = new ExploreTilesWorker(
            NullLogger<ExploreTilesWorker>.Instance,
            activities.Object,
            tiles.Object,
            sync);
        return (worker, activities, tiles, users);
    }
}
