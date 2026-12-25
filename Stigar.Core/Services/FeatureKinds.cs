namespace Stigar.Core.Services;

public static class FeatureKinds
{
    public const string Peak = "peak";
    public const string Path = "path";
    public const string ProtectedArea = "protectedArea";
    public const string AdminBoundary = "adminBoundary";
    public const string Race = "race";

    /// <summary>
    /// Tile-query marker kind for an admin boundary level. Levels are stored in one
    /// <c>admin_boundaries</c> table, so a level-4 query must not suppress a level-2 country
    /// fetch (or vice versa) for the same storage tile.
    /// </summary>
    public static string AdminBoundaryQueryKind(int adminLevel) => $"{AdminBoundary}:{adminLevel}";
}
