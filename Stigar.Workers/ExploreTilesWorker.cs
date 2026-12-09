using System.Text.Json;
using Microsoft.Extensions.Logging;
using Stigar.Core.Geo;
using Stigar.Core.Jobs;
using Stigar.Core.Models;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres;

namespace Stigar.Workers;

/// <summary>
/// Computes the self-hosted Explorer/Squadrats grid for one activity. z17 cells come from the
/// full activity polyline; z14 cells are rolled up from z17 by parent shift, never traversed a
/// second time. Each zoom's visit counters are updated by atomic SQL in the repository, so the
/// per-activity key replacement plus diff makes a replay harmless.
/// </summary>
public class ExploreTilesWorker(
    ILogger<ExploreTilesWorker> logger,
    IActivityRepository activityRepository,
    IExploreTileRepository exploreTileRepository,
    UserSyncStatusService userSyncStatusService) : IExploreTilesJob
{
    private const int Z14 = 14;
    private const int Z17 = 17;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public async Task ExecuteAsync(ActivityIdJob job, CancellationToken cancellationToken)
    {
        using var timings = new JobTimings(logger, nameof(ExploreTilesWorker), job.ActivityId);

        try
        {
            var activity = await timings.MeasureAsync("db", () =>
                activityRepository.GetById(job.ActivityId, cancellationToken))
                ?? throw new InvalidOperationException($"Activity {job.ActivityId} was not found.");

            var z17Keys = timings.Measure("calculate", () =>
                ExploreTileCalculator.ComputePackedKeys(activity.Polyline, Z17));
            var z14Keys = timings.Measure("calculate", () =>
                ExploreTileCalculator.RollUpToZ14(z17Keys));

            await ProcessZoomAsync(activity, Z17, z17Keys, timings, cancellationToken);
            await ProcessZoomAsync(activity, Z14, z14Keys, timings, cancellationToken);

            await timings.MeasureAsync("db", () =>
                userSyncStatusService.TryMarkActivityStageProcessed(
                    activity.UserId, activity.Id, ActivitySyncStage.ActivityExploreTiles, job.Epoch, cancellationToken));
        }
        catch (Exception ex)
        {
            // Hangfire retries only when the exception escapes the job method.
            logger.LogError(ex, "Failed to compute explore tiles for activity {ActivityId}", job.ActivityId);
            throw;
        }
    }

    private async Task ProcessZoomAsync(
        Activity activity,
        int zoom,
        IReadOnlyList<long> newKeys,
        JobTimings timings,
        CancellationToken cancellationToken)
    {
        var oldKeys = await timings.MeasureAsync("db", () =>
            exploreTileRepository.GetActivityKeysAsync(activity.Id, zoom, cancellationToken));

        var old = new HashSet<long>(oldKeys);
        var current = new HashSet<long>(newKeys);

        var added = current.Except(old).Select(key => ExploreTileCalculator.Unpack(key, zoom)).ToList();
        var removed = old.Except(current).Select(key => ExploreTileCalculator.Unpack(key, zoom)).ToList();

        if (added.Count > 0)
        {
            await timings.MeasureAsync("db", () =>
                exploreTileRepository.IncrementVisitsAsync(
                    activity.UserId, zoom, added, activity.Id, cancellationToken));
        }
        if (removed.Count > 0)
        {
            await timings.MeasureAsync("db", () =>
                exploreTileRepository.DecrementVisitsAsync(activity.UserId, zoom, removed, cancellationToken));
        }

        await timings.MeasureAsync("db", () =>
            exploreTileRepository.ReplaceActivityKeysAsync(
                activity.Id, activity.UserId, zoom, newKeys, cancellationToken));

        // Rebuild the cached overlay payload from the post-diff user grid, for both zooms, inside
        // the same job so a completed stage always has a matching cache.
        var tiles = await timings.MeasureAsync("db", () =>
            exploreTileRepository.GetUserTilesAsync(activity.UserId, zoom, cancellationToken));
        var payload = timings.Measure("calculate", () => ExplorePayloadBuilder.Build(tiles));
        var json = timings.Measure("calculate", () => JsonSerializer.Serialize(payload, WebJson));

        await timings.MeasureAsync("db", () =>
            exploreTileRepository.UpsertPayloadAsync(activity.UserId, zoom, json, cancellationToken));
    }
}
