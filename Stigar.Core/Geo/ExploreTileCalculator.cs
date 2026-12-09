namespace Stigar.Core.Geo;

public static class ExploreTileCalculator
{
    /// <summary>
    /// Maximum ground distance, in metres, allowed between two consecutive recorded
    /// GPS points before the pair is treated as a paused-GPS jump / data gap and the
    /// grid between them is not walked.
    /// </summary>
    /// <remarks>
    /// Tradeoff: a larger bound lets long straight lines from paused trackers pollute
    /// the visited grid, while a smaller bound drops cells genuinely crossed during a
    /// fast segment (downhill cycling, interpolated tunnels). 5 km is well above any
    /// realistic sampling interval yet still catches multi-kilometre gaps.
    /// </remarks>
    public const double MaxSegmentDistanceMetres = 5_000.0;

    public static long Pack(int x, int y, int zoom)
        => ((long)x << zoom) | (uint)y;

    public static (int x, int y) Unpack(long key, int zoom)
        => ((int)(key >> zoom), (int)(key & ((1L << zoom) - 1)));

    public static IReadOnlyList<long> ComputePackedKeys(string? polyline, int zoom)
    {
        var points = GeoSpatialFunctions.DecodePolyline(polyline).ToList();
        if (points.Count < 2)
            return [];

        var keys = new List<long>();
        var seen = new HashSet<long>();

        for (var i = 0; i < points.Count - 1; i++)
        {
            var from = points[i];
            var to = points[i + 1];
            if (GeoSpatialFunctions.DistanceTo(from, to) > MaxSegmentDistanceMetres)
                continue;

            var start = SlippyTileCalculator.WGS84ToTileIndex(from, zoom);
            var end = SlippyTileCalculator.WGS84ToTileIndex(to, zoom);

            WalkGrid(start, end, (x, y) =>
            {
                var key = Pack(x, y, zoom);
                if (seen.Add(key))
                    keys.Add(key);
            });
        }

        return keys;
    }

    public static IReadOnlyList<long> RollUpToZ14(IReadOnlyList<long> z17Keys)
    {
        var keys = new List<long>(z17Keys.Count);
        var seen = new HashSet<long>();

        foreach (var key in z17Keys)
        {
            var (x, y) = Unpack(key, 17);
            var parent = Pack(x >> 3, y >> 3, 14);
            if (seen.Add(parent))
                keys.Add(parent);
        }

        return keys;
    }

    /// <summary>
    /// Amanatides-Woo style digital differential walk across grid cells. The ray
    /// leaves the centre of <paramref name="from"/> and reaches the centre of
    /// <paramref name="to"/> at parameter t == 1, so every cell the segment crosses
    /// is emitted once, in traversal order, including cells with no endpoint inside.
    /// </summary>
    private static void WalkGrid((int x, int y) from, (int x, int y) to, Action<int, int> emit)
    {
        var x = from.x;
        var y = from.y;
        emit(x, y);

        var dx = to.x - from.x;
        var dy = to.y - from.y;
        if (dx == 0 && dy == 0)
            return;

        var stepX = Math.Sign(dx);
        var stepY = Math.Sign(dy);
        var absDx = Math.Abs(dx);
        var absDy = Math.Abs(dy);

        // A cell is one unit wide; from its centre the first grid line is half a
        // unit away, subsequent lines one unit apart.
        var tMaxX = stepX == 0 ? double.PositiveInfinity : 0.5 / absDx;
        var tMaxY = stepY == 0 ? double.PositiveInfinity : 0.5 / absDy;
        var tDeltaX = stepX == 0 ? double.PositiveInfinity : 1.0 / absDx;
        var tDeltaY = stepY == 0 ? double.PositiveInfinity : 1.0 / absDy;

        var maxSteps = absDx + absDy + 2; // guard: at most one step per crossed grid line
        for (var step = 0; step < maxSteps && (x != to.x || y != to.y); step++)
        {
            if (tMaxX < tMaxY)
            {
                x += stepX;
                tMaxX += tDeltaX;
            }
            else
            {
                y += stepY;
                tMaxY += tDeltaY;
            }
            emit(x, y);
        }
    }
}
