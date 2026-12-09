using Stigar.Core.Models.Explore;

namespace Stigar.Core.Geo;

public static class ExplorePayloadBuilder
{
    public static ExplorePayload Build(IEnumerable<(int x, int y)> tiles)
    {
        // SortedSet<(int, int)> orders by x then y, which is the frontend contract.
        var unique = new SortedSet<(int x, int y)>(tiles);
        var payload = new ExplorePayload
        {
            Tiles = unique.Select(t => new ExploreTileDto(t.x, t.y)).ToList(),
            Square = FindLargestSquare(unique),
        };

        if (unique.Count == 0)
            return payload;

        var components = FindComponents(unique)
            .OrderByDescending(component => component.Count)
            .ThenBy(component => component[0].x)
            .ThenBy(component => component[0].y)
            .ToList();

        payload.Cluster = components[0]
            .Select(t => new ExploreTileDto(t.x, t.y))
            .ToList();
        payload.RestCluster = components.Skip(1)
            .SelectMany(component => component)
            .OrderBy(t => t.x)
            .ThenBy(t => t.y)
            .Select(t => new ExploreTileDto(t.x, t.y))
            .ToList();

        return payload;
    }

    /// <summary>
    /// Sparse maximal-square DP: a cell ending a k-by-k filled block has size
    /// 1 + min(left, up, diagonal). Only hash lookups, so cost is linear in the
    /// number of visited cells rather than in the (huge) coordinate range.
    /// </summary>
    private static ExploreSquareDto FindLargestSquare(SortedSet<(int x, int y)> cells)
    {
        if (cells.Count == 0)
            return new ExploreSquareDto(0, 0, 0, 0);

        var sizes = new Dictionary<(int x, int y), int>(cells.Count);
        var bestSize = 0;
        var bestX1 = 0;
        var bestY1 = 0;
        var bestX2 = 0;
        var bestY2 = 0;

        // Sorted order guarantees left/up/diagonal predecessors are already known.
        foreach (var (x, y) in cells)
        {
            var left = sizes.TryGetValue((x - 1, y), out var l) ? l : 0;
            var up = sizes.TryGetValue((x, y - 1), out var u) ? u : 0;
            var diagonal = sizes.TryGetValue((x - 1, y - 1), out var d) ? d : 0;
            var size = 1 + Math.Min(left, Math.Min(up, diagonal));
            sizes[(x, y)] = size;

            var x1 = x - size + 1;
            var y1 = y - size + 1;
            if (size > bestSize || (size == bestSize && (x1 < bestX1 || (x1 == bestX1 && y1 < bestY1))))
            {
                bestSize = size;
                bestX1 = x1;
                bestY1 = y1;
                bestX2 = x;
                bestY2 = y;
            }
        }

        return new ExploreSquareDto(bestX1, bestY1, bestX2, bestY2);
    }

    private static List<List<(int x, int y)>> FindComponents(IEnumerable<(int x, int y)> cells)
    {
        var remaining = new HashSet<(int x, int y)>(cells);
        var components = new List<List<(int x, int y)>>();

        foreach (var seed in cells)
        {
            if (!remaining.Remove(seed))
                continue;

            var component = new List<(int x, int y)>();
            var queue = new Queue<(int x, int y)>();
            queue.Enqueue(seed);

            while (queue.Count > 0)
            {
                var cell = queue.Dequeue();
                component.Add(cell);
                EnqueueIfPresent(cell.x - 1, cell.y);
                EnqueueIfPresent(cell.x + 1, cell.y);
                EnqueueIfPresent(cell.x, cell.y - 1);
                EnqueueIfPresent(cell.x, cell.y + 1);
            }

            component.Sort();
            components.Add(component);

            void EnqueueIfPresent(int nx, int ny)
            {
                var neighbour = (nx, ny);
                if (remaining.Remove(neighbour))
                    queue.Enqueue(neighbour);
            }
        }

        return components;
    }
}
