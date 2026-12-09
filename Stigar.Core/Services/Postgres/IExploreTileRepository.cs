namespace Stigar.Core.Services.Postgres;

/// <summary>
/// Persistence for the self-hosted Explorer/Squadrats grid. Visit mutations are single atomic
/// SQL statements so concurrent workers can update the same user's tiles safely.
/// </summary>
public interface IExploreTileRepository
{
    Task<IReadOnlyList<long>> GetActivityKeysAsync(string activityId, int zoom, CancellationToken ct = default);

    /// <summary>Replaces the activity's packed keys atomically; requires no prior row.</summary>
    Task ReplaceActivityKeysAsync(
        string activityId, string userId, int zoom, IReadOnlyList<long> keys, CancellationToken ct = default);

    /// <summary>Atomically increments each tile, preserving first_activity_id/first_seen_at on conflict.</summary>
    Task IncrementVisitsAsync(
        string userId, int zoom, IReadOnlyList<(int x, int y)> tiles, string activityId, CancellationToken ct = default);

    /// <summary>Atomically decrements each tile and deletes rows that reach zero.</summary>
    Task DecrementVisitsAsync(
        string userId, int zoom, IReadOnlyList<(int x, int y)> tiles, CancellationToken ct = default);

    Task<IReadOnlyList<(int x, int y)>> GetUserTilesAsync(string userId, int zoom, CancellationToken ct = default);

    Task UpsertPayloadAsync(string userId, int zoom, string json, CancellationToken ct = default);

    Task<string?> GetPayloadAsync(string userId, int zoom, CancellationToken ct = default);
}
