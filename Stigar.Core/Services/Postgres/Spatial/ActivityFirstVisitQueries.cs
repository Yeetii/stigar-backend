using Npgsql;

namespace Stigar.Core.Services.Postgres.Spatial;

/// <summary>
/// The earliest of the user's activities linked to an entity: MIN(start_date_local) with ties
/// broken by the lower activity id.
/// </summary>
public sealed record EntityFirstVisit(string EntityId, string FirstActivityId);

/// <summary>A highway linked to a page activity and the shard tile its feature is stored in.</summary>
public sealed record HighwayTileVisit(string HighwayId, int TileX, int TileY);

/// <summary>
/// Read-only MIN(start_date_local) attribution queries over the activity junction tables. An
/// entity counts as "new" for a returned activity when that activity holds the earliest local
/// start date among all of the user's activities linked to the entity; ties are broken by the
/// lower activity id. This mirrors the firstAscent pattern in GetAllSummitedPeaks and the
/// visited-paths SummarySql aggregation. Junction created_at is deliberately not used: rows
/// are deleted and reinserted on every reprocessing, so it reflects last-processed time, not
/// the first visit.
/// </summary>
public static class ActivityFirstVisitQueries
{
    private const string PeakFirstVisitSql = """
        SELECT peak_id, first_activity_id
        FROM (
            SELECT DISTINCT ON (s.peak_id)
                   s.peak_id,
                   a.id AS first_activity_id
            FROM activity_summits s
            JOIN activities a ON a.id = s.activity_id
            WHERE s.user_id = @user_id
            ORDER BY s.peak_id, a.start_date_local, a.id
        ) firsts
        WHERE firsts.first_activity_id = ANY(@page_activity_ids)
        ORDER BY firsts.peak_id
        """;

    private const string AreaFirstVisitSql = """
        SELECT area_id, first_activity_id
        FROM (
            SELECT DISTINCT ON (v.area_id)
                   v.area_id,
                   a.id AS first_activity_id
            FROM activity_visited_areas v
            JOIN activities a ON a.id = v.activity_id
            WHERE v.user_id = @user_id
            ORDER BY v.area_id, a.start_date_local, a.id
        ) firsts
        WHERE firsts.first_activity_id = ANY(@page_activity_ids)
        ORDER BY firsts.area_id
        """;

    private const string HighwayFirstVisitSql = """
        SELECT highway_id, first_activity_id
        FROM (
            SELECT DISTINCT ON (h.highway_id)
                   h.highway_id,
                   a.id AS first_activity_id
            FROM activity_visited_tiles t
            CROSS JOIN LATERAL unnest(t.highway_ids) AS h(highway_id)
            JOIN activities a ON a.id = t.activity_id
            WHERE t.user_id = @user_id
            ORDER BY h.highway_id, a.start_date_local, a.id
        ) firsts
        WHERE firsts.first_activity_id = ANY(@page_activity_ids)
        ORDER BY firsts.highway_id
        """;

    private const string HighwayTileVisitSql = """
        SELECT highway_id, tile_x, tile_y
        FROM (
            SELECT DISTINCT ON (h.highway_id)
                   h.highway_id, t.tile_x, t.tile_y
            FROM activity_visited_tiles t
            CROSS JOIN LATERAL unnest(t.highway_ids) AS h(highway_id)
            JOIN activities a ON a.id = t.activity_id
            WHERE t.user_id = @user_id
              AND t.activity_id = ANY(@page_activity_ids)
              AND h.highway_id = ANY(@highway_ids)
            ORDER BY h.highway_id, a.start_date_local, a.id, t.tile_x, t.tile_y
        ) firsts
        ORDER BY firsts.highway_id
        """;

    /// <summary>Returns, for each peak first visited by one of the page activities, the winning peak and activity ids.</summary>
    public static async Task<IReadOnlyList<EntityFirstVisit>> GetPeakFirstVisitsAsync(
        NpgsqlDataSource dataSource,
        string userId,
        IReadOnlyList<string> pageActivityIds,
        CancellationToken cancellationToken = default)
        => await ReadFirstVisitsAsync(dataSource, PeakFirstVisitSql, userId, pageActivityIds, cancellationToken);

    /// <summary>Returns, for each area first entered by one of the page activities, the winning area and activity ids.</summary>
    public static async Task<IReadOnlyList<EntityFirstVisit>> GetAreaFirstVisitsAsync(
        NpgsqlDataSource dataSource,
        string userId,
        IReadOnlyList<string> pageActivityIds,
        CancellationToken cancellationToken = default)
        => await ReadFirstVisitsAsync(dataSource, AreaFirstVisitSql, userId, pageActivityIds, cancellationToken);

    /// <summary>Returns, for each highway first visited by one of the page activities, the winning highway and activity ids.</summary>
    public static async Task<IReadOnlyList<EntityFirstVisit>> GetHighwayFirstVisitsAsync(
        NpgsqlDataSource dataSource,
        string userId,
        IReadOnlyList<string> pageActivityIds,
        CancellationToken cancellationToken = default)
        => await ReadFirstVisitsAsync(dataSource, HighwayFirstVisitSql, userId, pageActivityIds, cancellationToken);

    /// <summary>
    /// Returns one shard tile per given highway, preferring the row linked by the highway's
    /// first-visit activity (same ordering as the first-visit queries); ties broken by the
    /// lowest tile coordinates. A highway linked by several page activities would otherwise
    /// yield one row per (activity, tile).
    /// </summary>
    public static async Task<IReadOnlyList<HighwayTileVisit>> GetHighwayTileVisitsAsync(
        NpgsqlDataSource dataSource,
        string userId,
        IReadOnlyList<string> pageActivityIds,
        IReadOnlyList<string> highwayIds,
        CancellationToken cancellationToken = default)
    {
        if (pageActivityIds.Count == 0 || highwayIds.Count == 0)
            return [];

        await using var command = dataSource.CreateCommand(HighwayTileVisitSql);
        command.Parameters.AddValue("user_id", userId);
        command.Parameters.AddValue("page_activity_ids", pageActivityIds.ToArray());
        command.Parameters.AddValue("highway_ids", highwayIds.ToArray());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<HighwayTileVisit>();
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new HighwayTileVisit(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2)));
        return result;
    }

    private static async Task<IReadOnlyList<EntityFirstVisit>> ReadFirstVisitsAsync(
        NpgsqlDataSource dataSource,
        string sql,
        string userId,
        IReadOnlyList<string> pageActivityIds,
        CancellationToken cancellationToken)
    {
        if (pageActivityIds.Count == 0)
            return [];

        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddValue("user_id", userId);
        command.Parameters.AddValue("page_activity_ids", pageActivityIds.ToArray());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<EntityFirstVisit>();
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new EntityFirstVisit(reader.GetString(0), reader.GetString(1)));
        return result;
    }
}
