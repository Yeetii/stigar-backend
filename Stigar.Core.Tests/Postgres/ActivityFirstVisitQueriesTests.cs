using Stigar.Core.Services.Postgres.Spatial;
using Xunit;

namespace Stigar.Core.Tests.Postgres;

/// <summary>
/// MIN(start_date_local) attribution over the junction tables: an entity is "new" only for the
/// user's earliest activity linked to it, ties broken by the lower activity id. Junction
/// created_at is never used for attribution.
/// </summary>
[Collection(PostgisCollection.Name)]
public sealed class ActivityFirstVisitQueriesTests(PostgisFixture fixture)
{
    private static readonly DateTime Older = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Newer = new(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);

    [SkippableFact]
    public async Task PeakFirstVisits_AttributeToEarliestActivityOnly()
    {
        await fixture.ResetAsync();
        await InsertActivityAsync("activity:older", Older);
        await InsertActivityAsync("activity:newer", Newer);
        await InsertPeakAsync("peak:1");
        await InsertPeakAsync("peak:2");
        await InsertSummitAsync("activity:older", "peak:1");
        await InsertSummitAsync("activity:newer", "peak:1");
        await InsertSummitAsync("activity:newer", "peak:2");

        var both = await ActivityFirstVisitQueries.GetPeakFirstVisitsAsync(
            fixture.DataSource, "user:1", ["activity:older", "activity:newer"]);
        Assert.Equal(
            [("peak:1", "activity:older"), ("peak:2", "activity:newer")],
            both.Select(v => (v.EntityId, v.FirstActivityId)));

        // peak:1 was first summited by the older activity, so it is NOT new for the newer one.
        var newerOnly = await ActivityFirstVisitQueries.GetPeakFirstVisitsAsync(
            fixture.DataSource, "user:1", ["activity:newer"]);
        Assert.Equal(
            [("peak:2", "activity:newer")],
            newerOnly.Select(v => (v.EntityId, v.FirstActivityId)));
    }

    [SkippableFact]
    public async Task PeakFirstVisits_TiesBreakByLowerActivityId()
    {
        await fixture.ResetAsync();
        await InsertActivityAsync("activity:2", Older);
        await InsertActivityAsync("activity:1", Older);
        await InsertPeakAsync("peak:1");
        await InsertSummitAsync("activity:2", "peak:1");
        await InsertSummitAsync("activity:1", "peak:1");

        var firsts = await ActivityFirstVisitQueries.GetPeakFirstVisitsAsync(
            fixture.DataSource, "user:1", ["activity:1", "activity:2"]);

        var first = Assert.Single(firsts);
        Assert.Equal("peak:1", first.EntityId);
        Assert.Equal("activity:1", first.FirstActivityId);
    }

    [SkippableFact]
    public async Task AreaFirstVisits_AttributeToEarliestActivityOnly()
    {
        await fixture.ResetAsync();
        await InsertActivityAsync("activity:older", Older);
        await InsertActivityAsync("activity:newer", Newer);
        await InsertAreaLinkAsync("activity:older", "country:se");
        await InsertAreaLinkAsync("activity:newer", "country:se");
        await InsertAreaLinkAsync("activity:newer", "admin:5");

        var both = await ActivityFirstVisitQueries.GetAreaFirstVisitsAsync(
            fixture.DataSource, "user:1", ["activity:older", "activity:newer"]);
        Assert.Equal(
            [("admin:5", "activity:newer"), ("country:se", "activity:older")],
            both.Select(v => (v.EntityId, v.FirstActivityId)));

        var newerOnly = await ActivityFirstVisitQueries.GetAreaFirstVisitsAsync(
            fixture.DataSource, "user:1", ["activity:newer"]);
        Assert.Equal(
            [("admin:5", "activity:newer")],
            newerOnly.Select(v => (v.EntityId, v.FirstActivityId)));
    }

    [SkippableFact]
    public async Task HighwayFirstVisits_AttributeAcrossTilesAndReturnShardTiles()
    {
        await fixture.ResetAsync();
        await InsertActivityAsync("activity:older", Older);
        await InsertActivityAsync("activity:newer", Newer);
        await InsertTileAsync("activity:older", 1, 2, ["way/10"]);
        await InsertTileAsync("activity:newer", 1, 2, ["way/10", "way/20"]);
        await InsertTileAsync("activity:newer", 5, 6, ["way/30"]);

        var pageIds = new[] { "activity:older", "activity:newer" };
        var firsts = await ActivityFirstVisitQueries.GetHighwayFirstVisitsAsync(
            fixture.DataSource, "user:1", pageIds);
        Assert.Equal(
            [("way/10", "activity:older"), ("way/20", "activity:newer"), ("way/30", "activity:newer")],
            firsts.Select(v => (v.EntityId, v.FirstActivityId)));

        var tiles = await ActivityFirstVisitQueries.GetHighwayTileVisitsAsync(
            fixture.DataSource, "user:1", pageIds, ["way/10", "way/20", "way/30"]);
        Assert.Equal(
            [("way/10", 1, 2), ("way/20", 1, 2), ("way/30", 5, 6)],
            tiles.Select(t => (t.HighwayId, t.TileX, t.TileY)));
    }

    [SkippableFact]
    public async Task FirstVisits_ActivityWithoutLinksYieldsNoDiscoveries()
    {
        await fixture.ResetAsync();
        await InsertActivityAsync("activity:none", Older);

        var pageIds = new[] { "activity:none" };
        Assert.Empty(await ActivityFirstVisitQueries.GetPeakFirstVisitsAsync(fixture.DataSource, "user:1", pageIds));
        Assert.Empty(await ActivityFirstVisitQueries.GetAreaFirstVisitsAsync(fixture.DataSource, "user:1", pageIds));
        Assert.Empty(await ActivityFirstVisitQueries.GetHighwayFirstVisitsAsync(fixture.DataSource, "user:1", pageIds));
        Assert.Empty(await ActivityFirstVisitQueries.GetHighwayTileVisitsAsync(fixture.DataSource, "user:1", pageIds, ["way/1"]));
    }

    private async Task InsertActivityAsync(string id, DateTime startDateLocal)
    {
        await fixture.ExecuteAsync("INSERT INTO users (id) VALUES ('user:1') ON CONFLICT DO NOTHING");
        await fixture.ExecuteAsync(
            """
            INSERT INTO activities (id, user_id, name, sport_type, start_date, start_date_local)
            VALUES (@id, 'user:1', 'Run', 'Run', @date, @date)
            """,
            ("id", id), ("date", startDateLocal));
    }

    private Task InsertPeakAsync(string id)
        => fixture.ExecuteAsync(
            """
            INSERT INTO peaks (id, name, elevation, tile_x, tile_y, geom)
            VALUES (@id, 'Peak', 1000, 1, 2, ST_SetSRID(ST_MakePoint(8.5, 46.9), 4326))
            """,
            ("id", id));

    private Task InsertSummitAsync(string activityId, string peakId)
        => fixture.ExecuteAsync(
            """
            INSERT INTO activity_summits (activity_id, user_id, peak_id)
            VALUES (@activity_id, 'user:1', @peak_id)
            """,
            ("activity_id", activityId), ("peak_id", peakId));

    private Task InsertAreaLinkAsync(string activityId, string areaId)
        => fixture.ExecuteAsync(
            """
            INSERT INTO activity_visited_areas (activity_id, user_id, area_id)
            VALUES (@activity_id, 'user:1', @area_id)
            """,
            ("activity_id", activityId), ("area_id", areaId));

    private Task InsertTileAsync(string activityId, int tileX, int tileY, string[] highwayIds)
        => fixture.ExecuteAsync(
            """
            INSERT INTO activity_visited_tiles (activity_id, user_id, tile_x, tile_y, highway_ids)
            VALUES (@activity_id, 'user:1', @tile_x, @tile_y, @highway_ids)
            """,
            ("activity_id", activityId), ("tile_x", tileX), ("tile_y", tileY), ("highway_ids", highwayIds));
}
