using Npgsql;
using NpgsqlTypes;

namespace Stigar.Core.Services.Postgres;

/// <summary>
/// Plain-Npgsql repository for the explore tile tables. Every visit mutation is one SQL
/// statement: never a read followed by a write in C#, because two jobs may update the same
/// user's tiles concurrently.
/// </summary>
public sealed class ExploreTileRepository(NpgsqlDataSource dataSource) : IExploreTileRepository
{
    private const string GetActivityKeysSql = """
        SELECT keys FROM explore_activity_tiles
        WHERE activity_id = @activity_id AND zoom = @zoom
        """;

    private const string ReplaceActivityKeysSql = """
        INSERT INTO explore_activity_tiles (activity_id, user_id, zoom, keys)
        VALUES (@activity_id, @user_id, @zoom, @keys)
        ON CONFLICT (activity_id, zoom) DO UPDATE SET
            user_id = EXCLUDED.user_id,
            keys = EXCLUDED.keys
        """;

    private const string IncrementVisitsSql = """
        INSERT INTO explore_user_tiles (user_id, zoom, x, y, visits, first_activity_id, first_seen_at)
        SELECT @user_id, @zoom, t.x, t.y, 1, @activity_id, NOW()
        FROM unnest(@xs::int[], @ys::int[]) AS t(x, y)
        ON CONFLICT (user_id, zoom, x, y) DO UPDATE
        SET visits = explore_user_tiles.visits + 1
        """;

    // One MERGE statement both deletes rows at zero and decrements the others. A CTE-based
    // UPDATE + DELETE cannot do this: the DELETE skips a row updated by the same command.
    private const string DecrementVisitsSql = """
        MERGE INTO explore_user_tiles AS live
        USING (SELECT t.x, t.y FROM unnest(@xs::int[], @ys::int[]) AS t(x, y)) AS src
        ON live.user_id = @user_id
           AND live.zoom = @zoom
           AND live.x = src.x
           AND live.y = src.y
        WHEN MATCHED AND live.visits <= 1 THEN
            DELETE
        WHEN MATCHED THEN
            UPDATE SET visits = live.visits - 1
        """;

    private const string GetUserTilesSql = """
        SELECT x, y FROM explore_user_tiles
        WHERE user_id = @user_id AND zoom = @zoom
        ORDER BY x, y
        """;

    private const string UpsertPayloadSql = """
        INSERT INTO explore_tile_payload (user_id, zoom, payload, computed_at)
        VALUES (@user_id, @zoom, @payload, NOW())
        ON CONFLICT (user_id, zoom) DO UPDATE SET
            payload = EXCLUDED.payload,
            computed_at = EXCLUDED.computed_at
        """;

    private const string GetPayloadSql = """
        SELECT payload::text FROM explore_tile_payload
        WHERE user_id = @user_id AND zoom = @zoom
        """;

    public async Task<IReadOnlyList<long>> GetActivityKeysAsync(
        string activityId, int zoom, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand(GetActivityKeysSql);
        AddActivityKey(command.Parameters, activityId, zoom);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return [];

        return await reader.GetFieldValueAsync<long[]>(0, ct);
    }

    public async Task ReplaceActivityKeysAsync(
        string activityId, string userId, int zoom, IReadOnlyList<long> keys, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand(ReplaceActivityKeysSql);
        AddActivityKey(command.Parameters, activityId, zoom);
        command.Parameters.AddValue("user_id", userId);

        // An empty array still needs its element type: an untyped empty array is "unknown"
        // to PostgreSQL and cannot be coerced to BIGINT[].
        command.Parameters.Add(new NpgsqlParameter("keys", NpgsqlDbType.Array | NpgsqlDbType.Bigint)
        {
            Value = keys?.ToArray() ?? [],
        });

        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task IncrementVisitsAsync(
        string userId, int zoom, IReadOnlyList<(int x, int y)> tiles,
        string activityId, CancellationToken ct = default)
    {
        // One activity contributes at most one visit per tile; ON CONFLICT DO UPDATE cannot
        // update the same row twice in a single statement.
        var pairs = (tiles ?? []).Distinct().ToList();
        if (pairs.Count == 0)
            return;

        await using var command = dataSource.CreateCommand(IncrementVisitsSql);
        AddUserAndZoom(command.Parameters, userId, zoom);
        command.Parameters.AddValue("activity_id", string.IsNullOrEmpty(activityId) ? null : activityId, NpgsqlDbType.Text);
        AddTiles(command.Parameters, pairs);

        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task DecrementVisitsAsync(
        string userId, int zoom, IReadOnlyList<(int x, int y)> tiles, CancellationToken ct = default)
    {
        var pairs = (tiles ?? []).Distinct().ToList();
        if (pairs.Count == 0)
            return;

        await using var command = dataSource.CreateCommand(DecrementVisitsSql);
        AddUserAndZoom(command.Parameters, userId, zoom);
        AddTiles(command.Parameters, pairs);

        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<(int x, int y)>> GetUserTilesAsync(
        string userId, int zoom, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand(GetUserTilesSql);
        AddUserAndZoom(command.Parameters, userId, zoom);

        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<(int x, int y)>();
        while (await reader.ReadAsync(ct))
            result.Add((reader.GetInt32(0), reader.GetInt32(1)));
        return result;
    }

    public async Task UpsertPayloadAsync(string userId, int zoom, string json, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand(UpsertPayloadSql);
        AddUserAndZoom(command.Parameters, userId, zoom);
        command.Parameters.AddJsonb("payload", json);

        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<string?> GetPayloadAsync(string userId, int zoom, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand(GetPayloadSql);
        AddUserAndZoom(command.Parameters, userId, zoom);

        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? PostgresValueMapping.ReadText(reader, 0) : null;
    }

    private static void AddActivityKey(NpgsqlParameterCollection parameters, string activityId, int zoom)
    {
        parameters.AddValue("activity_id", activityId);
        parameters.AddValue("zoom", (short)zoom, NpgsqlDbType.Smallint);
    }

    private static void AddUserAndZoom(NpgsqlParameterCollection parameters, string userId, int zoom)
    {
        parameters.AddValue("user_id", userId);
        parameters.AddValue("zoom", (short)zoom, NpgsqlDbType.Smallint);
    }

    private static void AddTiles(NpgsqlParameterCollection parameters, IReadOnlyList<(int x, int y)> pairs)
    {
        parameters.Add(new NpgsqlParameter("xs", NpgsqlDbType.Array | NpgsqlDbType.Integer)
        {
            Value = pairs.Select(pair => pair.x).ToArray(),
        });
        parameters.Add(new NpgsqlParameter("ys", NpgsqlDbType.Array | NpgsqlDbType.Integer)
        {
            Value = pairs.Select(pair => pair.y).ToArray(),
        });
    }
}
