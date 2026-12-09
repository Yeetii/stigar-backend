using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Stigar.Core.Services.Postgres;
using Xunit;

namespace Stigar.Core.Tests.Postgres;

[Collection(PostgisCollection.Name)]
public sealed class ExploreTileRepositoryTests(PostgisFixture fixture)
{
    private ExploreTileRepository Repository => new(fixture.DataSource);

    [SkippableFact]
    public async Task Schema_CreatesExpectedTablesConstraintsAndIndexes()
    {
        await ResetAsync();

        var columns = await ReadColumnsAsync();
        Assert.Equal(("text", "text", "NO"), Column(columns, "explore_user_tiles", "user_id"));
        Assert.Equal(("smallint", "int2", "NO"), Column(columns, "explore_user_tiles", "zoom"));
        Assert.Equal(("integer", "int4", "NO"), Column(columns, "explore_user_tiles", "x"));
        Assert.Equal(("integer", "int4", "NO"), Column(columns, "explore_user_tiles", "y"));
        Assert.Equal(("integer", "int4", "NO"), Column(columns, "explore_user_tiles", "visits"));
        Assert.Equal(("text", "text", "YES"), Column(columns, "explore_user_tiles", "first_activity_id"));
        Assert.Equal(("timestamp with time zone", "timestamptz", "YES"), Column(columns, "explore_user_tiles", "first_seen_at"));

        Assert.Equal(("text", "text", "NO"), Column(columns, "explore_activity_tiles", "activity_id"));
        Assert.Equal(("text", "text", "NO"), Column(columns, "explore_activity_tiles", "user_id"));
        Assert.Equal(("smallint", "int2", "NO"), Column(columns, "explore_activity_tiles", "zoom"));
        Assert.Equal(("ARRAY", "_int8", "NO"), Column(columns, "explore_activity_tiles", "keys"));

        Assert.Equal(("text", "text", "NO"), Column(columns, "explore_tile_payload", "user_id"));
        Assert.Equal(("smallint", "int2", "NO"), Column(columns, "explore_tile_payload", "zoom"));
        Assert.Equal(("jsonb", "jsonb", "NO"), Column(columns, "explore_tile_payload", "payload"));
        Assert.Equal(("timestamp with time zone", "timestamptz", "NO"), Column(columns, "explore_tile_payload", "computed_at"));

        Assert.Equal(new[] { "user_id", "zoom", "x", "y" }, await ReadPrimaryKeyAsync("explore_user_tiles"));
        Assert.Equal(new[] { "activity_id", "zoom" }, await ReadPrimaryKeyAsync("explore_activity_tiles"));
        Assert.Equal(new[] { "user_id", "zoom" }, await ReadPrimaryKeyAsync("explore_tile_payload"));

        foreach (var index in new[]
        {
            "idx_explore_user_tiles_user_zoom",
            "idx_explore_activity_tiles_user_zoom",
            "idx_explore_tile_payload_user_zoom",
        })
            Assert.True(await IndexExistsAsync(index), $"Missing index {index}");
    }

    [SkippableFact]
    public async Task Schema_UserTilesEnforceCompositePrimaryKey()
    {
        await ResetAsync();
        await Repository.IncrementVisitsAsync("user:1", 17, [(10, 20)], "a1");

        await Assert.ThrowsAsync<PostgresException>(() =>
            fixture.ExecuteAsync("""
                INSERT INTO explore_user_tiles (user_id, zoom, x, y, visits)
                VALUES ('user:1', 17, 10, 20, 5)
                """));
    }

    [SkippableFact]
    public async Task IncrementVisits_InsertsOnceAndOnlySetsFirstActivityOnInsert()
    {
        await ResetAsync();

        await Repository.IncrementVisitsAsync("user:1", 17, [(1, 2)], "a1");

        var first = await ReadTileAsync("user:1", 17, 1, 2);
        Assert.True(first.Exists);
        Assert.Equal(1, first.Visits);
        Assert.Equal("a1", first.FirstActivityId);
        Assert.NotNull(first.FirstSeenAt);

        await Repository.IncrementVisitsAsync("user:1", 17, [(1, 2)], "a2");

        var second = await ReadTileAsync("user:1", 17, 1, 2);
        Assert.Equal(2, second.Visits);
        Assert.Equal("a1", second.FirstActivityId);
        Assert.Equal(first.FirstSeenAt, second.FirstSeenAt);

        await Repository.IncrementVisitsAsync("user:1", 17, [(3, 4)], "a2");
        var other = await ReadTileAsync("user:1", 17, 3, 4);
        Assert.Equal(1, other.Visits);
        Assert.Equal("a2", other.FirstActivityId);
    }

    [SkippableFact]
    public async Task IncrementVisits_DeduplicatesTilesWithinOneCall()
    {
        await ResetAsync();

        await Repository.IncrementVisitsAsync("user:1", 17, [(1, 2), (1, 2), (1, 2)], "a1");

        var tile = await ReadTileAsync("user:1", 17, 1, 2);
        Assert.Equal(1, tile.Visits);
    }

    [SkippableFact]
    public async Task IncrementVisits_ConcurrentCallsBothCount()
    {
        await ResetAsync();

        await Task.WhenAll(
            Repository.IncrementVisitsAsync("user:1", 17, [(1, 2)], "a1"),
            Repository.IncrementVisitsAsync("user:1", 17, [(1, 2)], "a2"));

        var tile = await ReadTileAsync("user:1", 17, 1, 2);
        Assert.Equal(2, tile.Visits);
    }

    [SkippableFact]
    public async Task DecrementVisits_DeletesAtZeroAndLeavesOtherTilesUntouched()
    {
        await ResetAsync();
        await Repository.IncrementVisitsAsync("user:1", 17, [(1, 2), (3, 4)], "a1");
        await Repository.IncrementVisitsAsync("user:1", 17, [(1, 2)], "a2");

        await Repository.DecrementVisitsAsync("user:1", 17, [(1, 2)]);
        Assert.Equal(1, (await ReadTileAsync("user:1", 17, 1, 2)).Visits);
        Assert.Equal(1, (await ReadTileAsync("user:1", 17, 3, 4)).Visits);

        await Repository.DecrementVisitsAsync("user:1", 17, [(1, 2)]);
        var atZero = await ReadTileAsync("user:1", 17, 1, 2);
        Assert.False(atZero.Exists, $"row still present with visits={atZero.Visits}");
        Assert.True((await ReadTileAsync("user:1", 17, 3, 4)).Exists);

        await Repository.DecrementVisitsAsync("user:1", 17, [(1, 2), (99, 99)]);
        Assert.Equal(
            [(3, 4)],
            await Repository.GetUserTilesAsync("user:1", 17));
    }

    [SkippableFact]
    public async Task DecrementVisits_ConcurrentCallsReachZeroExactlyOnce()
    {
        await ResetAsync();
        await Repository.IncrementVisitsAsync("user:1", 17, [(1, 2)], "a1");
        await Repository.IncrementVisitsAsync("user:1", 17, [(1, 2)], "a2");

        await Task.WhenAll(
            Repository.DecrementVisitsAsync("user:1", 17, [(1, 2)]),
            Repository.DecrementVisitsAsync("user:1", 17, [(1, 2)]));

        Assert.Empty(await Repository.GetUserTilesAsync("user:1", 17));
    }

    [SkippableFact]
    public async Task ActivityKeys_RoundTripBigIntKeysAndReplacingSameValuesIsIdempotent()
    {
        await ResetAsync();

        Assert.Empty(await Repository.GetActivityKeysAsync("missing", 17));

        long bigKey = (131071L << 17) | 131071; // 34-bit z17 key; cannot fit in INTEGER
        await Repository.ReplaceActivityKeysAsync("a1", "user:1", 17, [1, 2, bigKey]);

        Assert.Equal(new[] { 1L, 2L, bigKey }, await Repository.GetActivityKeysAsync("a1", 17));
        Assert.Equal("user:1", await ReadActivityUserAsync("a1", 17));

        await Repository.ReplaceActivityKeysAsync("a1", "user:1", 17, [1, 2, bigKey]);
        Assert.Equal(new[] { 1L, 2L, bigKey }, await Repository.GetActivityKeysAsync("a1", 17));

        await Repository.ReplaceActivityKeysAsync("a1", "user:1", 17, [9]);
        Assert.Equal(new[] { 9L }, await Repository.GetActivityKeysAsync("a1", 17));
        Assert.Empty(await Repository.GetActivityKeysAsync("a2", 17));
    }

    [SkippableFact]
    public async Task GetUserTiles_FiltersByUserAndZoom()
    {
        await ResetAsync();

        await Repository.IncrementVisitsAsync("user:1", 14, [(10, 20)], "a1");
        await Repository.IncrementVisitsAsync("user:1", 17, [(80, 160), (81, 161)], "a1");
        await Repository.IncrementVisitsAsync("user:2", 17, [(82, 162)], "a2");

        Assert.Equal([(10, 20)], await Repository.GetUserTilesAsync("user:1", 14));
        Assert.Equal([(80, 160), (81, 161)], await Repository.GetUserTilesAsync("user:1", 17));
        Assert.Equal([(82, 162)], await Repository.GetUserTilesAsync("user:2", 17));
        Assert.Empty(await Repository.GetUserTilesAsync("user:3", 17));
    }

    [SkippableFact]
    public async Task Payload_RoundTripsAndOverwritesPerUserAndZoom()
    {
        await ResetAsync();

        Assert.Null(await Repository.GetPayloadAsync("user:1", 14));

        const string first = """{"tiles":[{"x":1,"y":2}],"square":{"x1":0,"y1":0,"x2":0,"y2":0},"cluster":[],"restCluster":[]}""";
        const string second = """{"tiles":[],"square":{"x1":0,"y1":0,"x2":0,"y2":0},"cluster":[],"restCluster":[]}""";

        await Repository.UpsertPayloadAsync("user:1", 14, first);
        var storedFirst = await Repository.GetPayloadAsync("user:1", 14);
        Assert.NotNull(storedFirst);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(first), JsonNode.Parse(storedFirst)));
        Assert.NotNull(await ReadComputedAtAsync("user:1", 14));

        await Repository.UpsertPayloadAsync("user:1", 14, second);
        var storedSecond = await Repository.GetPayloadAsync("user:1", 14);
        Assert.NotNull(storedSecond);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(second), JsonNode.Parse(storedSecond)));
        Assert.Null(await Repository.GetPayloadAsync("user:1", 17));
        Assert.Null(await Repository.GetPayloadAsync("user:2", 14));
    }

    [Fact]
    public void AddPostgresCoreRepositories_StillResolvesExistingRepositories()
    {
        fixture.RequireDocker();

        var services = new ServiceCollection();
        services.AddSingleton<NpgsqlDataSource>(fixture.DataSource);
        services.AddPostgresCoreRepositories();

        using var provider = services.BuildServiceProvider();
        Assert.IsType<UserRepository>(provider.GetRequiredService<IUserRepository>());
        Assert.IsType<SessionRepository>(provider.GetRequiredService<ISessionRepository>());
        Assert.IsType<UserSyncItemRepository>(provider.GetRequiredService<IUserSyncItemRepository>());
        Assert.IsType<ActivityRepository>(provider.GetRequiredService<IActivityRepository>());
        Assert.IsType<PeaksGroupRepository>(provider.GetRequiredService<IPeaksGroupRepository>());
        Assert.IsType<ExploreTileRepository>(provider.GetRequiredService<IExploreTileRepository>());
        Assert.Same(
            provider.GetRequiredService<IExploreTileRepository>(),
            provider.GetRequiredService<IExploreTileRepository>());
    }

    private async Task ResetAsync()
    {
        fixture.RequireDocker();
        await fixture.ExecuteAsync(File.ReadAllText(FindMigration()));
        await fixture.ExecuteAsync(
            "TRUNCATE TABLE explore_activity_tiles, explore_user_tiles, explore_tile_payload");
    }

    private static string FindMigration()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "deploy", "init-db", "07-add-explore-tiles.sql");
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException("Could not locate the explore-tiles migration from the test output directory.");
    }

    private async Task<(bool Exists, int Visits, string? FirstActivityId, DateTime? FirstSeenAt)> ReadTileAsync(
        string userId, int zoom, int x, int y)
    {
        await using var command = fixture.DataSource.CreateCommand("""
            SELECT visits, first_activity_id, first_seen_at
            FROM explore_user_tiles
            WHERE user_id = @user_id AND zoom = @zoom AND x = @x AND y = @y
            """);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("zoom", (short)zoom);
        command.Parameters.AddWithValue("x", x);
        command.Parameters.AddWithValue("y", y);

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return (false, 0, null, null);

        return (
            true,
            reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetDateTime(2));
    }

    private async Task<string?> ReadActivityUserAsync(string activityId, int zoom)
    {
        await using var command = fixture.DataSource.CreateCommand("""
            SELECT user_id FROM explore_activity_tiles WHERE activity_id = @activity_id AND zoom = @zoom
            """);
        command.Parameters.AddWithValue("activity_id", activityId);
        command.Parameters.AddWithValue("zoom", (short)zoom);
        return (string?)(await command.ExecuteScalarAsync());
    }

    private async Task<DateTime?> ReadComputedAtAsync(string userId, int zoom)
    {
        await using var command = fixture.DataSource.CreateCommand("""
            SELECT computed_at FROM explore_tile_payload WHERE user_id = @user_id AND zoom = @zoom
            """);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("zoom", (short)zoom);
        var value = await command.ExecuteScalarAsync();
        return value is DateTime timestamp ? timestamp : null;
    }

    private async Task<Dictionary<(string Table, string Column), (string DataType, string UdtName, string Nullable)>> ReadColumnsAsync()
    {
        await using var command = fixture.DataSource.CreateCommand("""
            SELECT table_name, column_name, data_type, udt_name, is_nullable
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name LIKE 'explore\_%'
            """);
        await using var reader = await command.ExecuteReaderAsync();

        var result = new Dictionary<(string, string), (string, string, string)>();
        while (await reader.ReadAsync())
            result[(reader.GetString(0), reader.GetString(1))] = (reader.GetString(2), reader.GetString(3), reader.GetString(4));
        return result;
    }

    private static (string DataType, string UdtName, string Nullable) Column(
        Dictionary<(string Table, string Column), (string DataType, string UdtName, string Nullable)> columns,
        string table, string column)
        => columns.TryGetValue((table, column), out var value)
            ? value
            : ("MISSING", "MISSING", "MISSING");

    private async Task<string[]> ReadPrimaryKeyAsync(string table)
    {
        await using var command = fixture.DataSource.CreateCommand("""
            SELECT k.column_name
            FROM information_schema.table_constraints tc
            JOIN information_schema.key_column_usage k
              ON k.constraint_name = tc.constraint_name AND k.table_schema = tc.table_schema
            WHERE tc.table_schema = 'public' AND tc.table_name = @table
              AND tc.constraint_type = 'PRIMARY KEY'
            ORDER BY k.ordinal_position
            """);
        command.Parameters.AddWithValue("table", table);

        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<string>();
        while (await reader.ReadAsync())
            result.Add(reader.GetString(0));
        return result.ToArray();
    }

    private async Task<bool> IndexExistsAsync(string name)
    {
        await using var command = fixture.DataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_indexes WHERE schemaname = 'public' AND indexname = @name)");
        command.Parameters.AddWithValue("name", name);
        return (bool)(await command.ExecuteScalarAsync())!;
    }
}
