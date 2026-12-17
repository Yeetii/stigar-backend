using Stigar.Core.Jobs;
using BAMCIS.GeoJSON;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stigar.Core.Geo;
using Stigar.Core.Models;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres;
using Stigar.Core.Services.Postgres.Spatial;
using Stigar.Core.Services.Shards;

namespace Stigar.Workers.Tests;

public class VisitedPathsWorkerTests
{
    [Fact]
    public void MatchPath_MatchesTwoPointLinesInNeighborCells()
    {
        var activityGrid = VisitedPathsWorker.BuildSearchCells([
            new Coordinate(0.00010, 0.00010)
        ]);

        var nearbyPath = new LineString([
            new Position(0.00055, 0.00010),
            new Position(0.00060, 0.00015)]);

        var farPath = new LineString([
            new Position(0.0030, 0.0030),
            new Position(0.0035, 0.0035)]);

        Assert.NotNull(VisitedPathsWorker.MatchPath(nearbyPath, activityGrid));
        Assert.Null(VisitedPathsWorker.MatchPath(farPath, activityGrid));
    }

    [Fact]
    public void MatchPath_UsesEarliestMatchingCellRank()
    {
        var activityGrid = VisitedPathsWorker.BuildSearchCells([
            new Coordinate(0.00010, 0.00010),
            new Coordinate(0.00040, 0.00040)
        ]);

        var duplicateCandidate = new LineString([
            new Position(0.00010, 0.00010),
            new Position(0.00060, 0.00010),
            new Position(0.00060, 0.00060)]);

        Assert.Equal(activityGrid[(0, 0)], VisitedPathsWorker.MatchPath(duplicateCandidate, activityGrid));
    }

    [Fact]
    public void MatchPath_RequiresActivityInAllThreePathThirds()
    {
        var path = new LineString([
            new Position(0.00010, 0.00010),
            new Position(0.00015, 0.00015),
            new Position(0.00310, 0.00310),
            new Position(0.00315, 0.00315),
            new Position(0.00610, 0.00610),
            new Position(0.00615, 0.00615)]);

        var activityGrid = VisitedPathsWorker.BuildSearchCells([
            new Coordinate(0.00010, 0.00010),
            new Coordinate(0.00310, 0.00310),
            new Coordinate(0.00610, 0.00610)
        ]);

        Assert.NotNull(VisitedPathsWorker.MatchPath(path, activityGrid));
    }

    [Fact]
    public void MatchPath_DoesNotCountPathWhenAnyThirdHasNoVisit()
    {
        var path = new LineString([
            new Position(0.00010, 0.00010),
            new Position(0.00015, 0.00015),
            new Position(0.00310, 0.00310),
            new Position(0.00315, 0.00315),
            new Position(0.00610, 0.00610),
            new Position(0.00615, 0.00615)]);

        var activityGrid = VisitedPathsWorker.BuildSearchCells([
            new Coordinate(0.00010, 0.00010),
            new Coordinate(0.00610, 0.00610)
        ]);

        Assert.Null(VisitedPathsWorker.MatchPath(path, activityGrid));
    }

    [Fact]
    public async Task Run_WritesVisitedPathLinksUsingPostgresRepositories()
    {
        const string userId = "user-1";
        const string activityId = "activity-1";
        var first = new Coordinate(10, 59);
        var last = new Coordinate(10.2, 59);
        var (firstX, firstY) = SlippyTileCalculator.WGS84ToTileIndex(first, 12);
        var (lastX, lastY) = SlippyTileCalculator.WGS84ToTileIndex(last, 12);

        var activity = new Activity
        {
            Id = activityId,
            UserId = userId,
            Name = "Morning Run",
            SportType = SportTypes.RUN,
            StartDate = DateTime.UtcNow,
            StartDateLocal = DateTime.UtcNow,
            Polyline = GeoSpatialFunctions.EncodePolyline([first, last]),
            ProcessingStatus = new ActivityProcessingStatus { VisitedPathsEpoch = 1 }
        };

        var activities = new Mock<IActivityRepository>();
        activities
            .Setup(r => r.GetByIds(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([activity]);
        activities
            .Setup(r => r.GetById(activityId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(activity);

        var repository = new Mock<IShardRepository>();
        repository.Setup(r => r.GetShardAsync(12, firstX, firstY, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Shard
            {
                Owned =
                [
                    new ShardFeature { Id = 1, Type = ShardFeatureType.Point },
                    MakeFragment(2, first)
                ]
            });
        repository.Setup(r => r.GetShardAsync(12, lastX, lastY, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Shard { Owned = [MakeFragment(3, last)] });
        var shards = new ShardFeatureClient(repository.Object, NullLogger<ShardFeatureClient>.Instance);

        var visitedPaths = new Mock<IActivityVisitedPathRepository>();
        var users = new Mock<IUserRepository>();
        var syncStatus = new UserSyncStatusService(users.Object, activities.Object);

        var worker = new VisitedPathsWorker(
            NullLogger<VisitedPathsWorker>.Instance,
            activities.Object,
            visitedPaths.Object,
            shards,
            syncStatus);

        await worker.ExecuteAsync(new ActivityIdJob { ActivityId = activityId }, CancellationToken.None);

        visitedPaths.Verify(r => r.RemoveByActivity(activityId, It.IsAny<CancellationToken>()), Times.Once);
        visitedPaths.Verify(
            r => r.AddRange(
                It.Is<IEnumerable<VisitedPathInput>>(paths => paths.Count() == 1
                    && paths.First().ActivityId == activityId
                    && paths.First().UserId == userId
                    && paths.First().OsmHighwayId == "way/123"
                    && paths.First().TileX == firstX
                    && paths.First().TileY == firstY),
                It.IsAny<CancellationToken>()),
            Times.Once);

        repository.Verify(r => r.GetShardAsync(12, lastX, lastY, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static ShardFeature MakeFragment(ulong id, Coordinate point) => new()
    {
        Id = id,
        Type = ShardFeatureType.LineString,
        OsmId = "way/123",
        Geometry = PackedGeometryCodec.Encode(new LineString(
            [new Position(point.Lng, point.Lat), new Position(point.Lng + 0.0001, point.Lat)])).bytes
    };
}
