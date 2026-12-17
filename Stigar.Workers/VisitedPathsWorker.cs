using BAMCIS.GeoJSON;
using Microsoft.Extensions.Logging;
using Stigar.Core.Geo;
using Stigar.Core.Jobs;
using Stigar.Core.Models;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres;
using Stigar.Core.Services.Postgres.Spatial;
using Stigar.Core.Services.Shards;

namespace Stigar.Workers;

public class VisitedPathsWorker(
    ILogger<VisitedPathsWorker> _logger,
    IActivityRepository _activityRepository,
    IActivityVisitedPathRepository _visitedPathRepository,
    ShardFeatureClient _highwaysShardFeatureClient,
    UserSyncStatusService _userSyncStatusService) : IVisitedPathsJob
{
    // Roughly 50 m. Match the activity cell and its eight neighbors.
    private const double GridCellSize = 0.0005;

    public async Task ExecuteAsync(ActivityIdJob job, CancellationToken cancellationToken)
    {
        var activityId = job.ActivityId;
        using var timings = new JobTimings(_logger, nameof(VisitedPathsWorker), activityId);

        var activities = await timings.MeasureAsync("db", () => _activityRepository.GetByIds([activityId], cancellationToken));
        var activity = activities.FirstOrDefault(a => a.Id == activityId &&
            !string.IsNullOrWhiteSpace(a.Polyline ?? a.SummaryPolyline));
        var activityPoints = timings.Measure("calculate", () => activity is null
            ? new List<Coordinate>()
            : GeoSpatialFunctions.DecodePolyline(activity.Polyline ?? activity.SummaryPolyline).ToList());

        if (activity is null || activityPoints.Count == 0)
        {
            _logger.LogInformation("Skipping activity {ActivityId} since it has no geodata", activityId);
            if (activity is not null)
            {
                await timings.MeasureAsync("db", () =>
                    _userSyncStatusService.TryMarkActivityStageProcessed(activity.UserId, activity.Id, ActivitySyncStage.VisitedPaths, job.Epoch, cancellationToken));
            }
            return;
        }

        var shardZoom = _highwaysShardFeatureClient.CanonicalZoom;
        var (activityCells, tiles) = timings.Measure("calculate", () => (
            BuildSearchCells(activityPoints),
            SlippyTileCalculator.TileIndicesByLine(activityPoints, shardZoom)));
        var matches = new Dictionary<string, (long CellRank, long Sequence, VisitedPathInput Path)>(StringComparer.Ordinal);

        await timings.MeasureAsync("match shards", async () =>
        {
            long sequence = 0;
            await foreach (var (osmId, line) in _highwaysShardFeatureClient.StreamHighwayLines(tiles, cancellationToken))
            {
                sequence++;
                var rank = MatchPath(line, activityCells);
                if (rank is null || (matches.TryGetValue(osmId, out var prior) && prior.CellRank <= rank.Value))
                    continue;

                var centroid = GeometryCentroidHelper.GetLineCentroid(line);
                var (x, y) = SlippyTileCalculator.WGS84ToTileIndex(centroid, shardZoom);
                matches[osmId] = (rank.Value, sequence, new VisitedPathInput(activity.Id, activity.UserId, osmId, x, y));
            }
        });

        var paths = timings.Measure("calculate", () => matches.Values
            .OrderBy(match => match.CellRank)
            .ThenBy(match => match.Sequence)
            .Select(match => match.Path)
            .ToList());
        _logger.LogInformation("Activity {ActivityId} visits {PathCount} paths by canonical osmId", activityId, paths.Count);

        cancellationToken.ThrowIfCancellationRequested();
        await timings.MeasureAsync("db", async () =>
        {
            await _visitedPathRepository.RemoveByActivity(activity.Id, cancellationToken);
            if (paths.Count > 0)
                await _visitedPathRepository.AddRange(paths, cancellationToken);
            await _userSyncStatusService.TryMarkActivityStageProcessed(activity.UserId, activity.Id, ActivitySyncStage.VisitedPaths, job.Epoch, cancellationToken);
        });
    }

    internal static Dictionary<(int, int), long> BuildSearchCells(IEnumerable<Coordinate> points)
    {
        // Keep the original cell traversal order so duplicate OSM fragments resolve to the same tile.
        var activityGrid = new HashSet<(int, int)>();
        var cells = new Dictionary<(int, int), long>();
        long rank = 0;
        foreach (var point in points)
        {
            var (lat, lng) = GetCell(point.Lat, point.Lng);
            if (!activityGrid.Add((lat, lng)))
                continue;

            for (var dLat = -1; dLat <= 1; dLat++)
            for (var dLng = -1; dLng <= 1; dLng++)
                cells.TryAdd((lat + dLat, lng + dLng), rank++);
        }

        return cells;
    }

    internal static long? MatchPath(LineString line, Dictionary<(int, int), long> activityCells)
    {
        var coordinates = line.Coordinates;
        var count = coordinates.Count();
        var index = 0;
        var required = 0;
        var matched = 0;
        var firstRank = long.MaxValue;
        foreach (var point in coordinates)
        {
            // A short line can have empty thirds; only require sections that contain vertices.
            var section = 1 << (int)(index++ * 3L / count);
            required |= section;
            if (activityCells.TryGetValue(GetCell(point.Latitude, point.Longitude), out var rank))
            {
                matched |= section;
                firstRank = Math.Min(firstRank, rank);
            }
        }

        return matched != 0 && matched == required ? firstRank : null;
    }

    private static (int, int) GetCell(double lat, double lng)
        => ((int)Math.Floor(lat / GridCellSize), (int)Math.Floor(lng / GridCellSize));
}
