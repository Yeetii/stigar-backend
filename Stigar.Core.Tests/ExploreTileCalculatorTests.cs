using Stigar.Core.Geo;
using Stigar.Core.Models;

namespace Stigar.Core.Tests;

public class ExploreTileCalculatorTests
{
    [Fact]
    public void Pack_ShouldProduceExactKeyAtZ17Max()
    {
        // (2^17 - 1) << 17 | (2^17 - 1) == 2^34 - 1, needs a long on every platform.
        Assert.Equal(17179869183L, ExploreTileCalculator.Pack(131071, 131071, 17));
    }

    [Fact]
    public void Pack_ShouldProduceExactKeyAtZ14()
    {
        Assert.Equal(144724817L, ExploreTileCalculator.Pack(8833, 4945, 14));
        Assert.Equal(268435455L, ExploreTileCalculator.Pack(16383, 16383, 14));
    }

    [Theory]
    [InlineData(0, 0, 14)]
    [InlineData(8833, 4945, 14)]
    [InlineData(16383, 16383, 14)]
    [InlineData(0, 0, 17)]
    [InlineData(8833, 4945, 17)]
    [InlineData(131071, 131071, 17)]
    public void PackUnpack_RoundTrip(int x, int y, int zoom)
    {
        var key = ExploreTileCalculator.Pack(x, y, zoom);
        var unpacked = ExploreTileCalculator.Unpack(key, zoom);

        Assert.Equal(x, unpacked.x);
        Assert.Equal(y, unpacked.y);
    }

    [Fact]
    public void RollUpToZ14_ShouldShiftParentAndDeduplicate()
    {
        var firstChild = ExploreTileCalculator.Pack(16, 24, 17); // parent (2,3)
        var secondChild = ExploreTileCalculator.Pack(23, 31, 17); // same parent (2,3)
        var otherChild = ExploreTileCalculator.Pack(24, 24, 17); // parent (3,3)

        var rolled = ExploreTileCalculator.RollUpToZ14([firstChild, secondChild, otherChild]);

        Assert.Equal(
            [ExploreTileCalculator.Pack(2, 3, 14), ExploreTileCalculator.Pack(3, 3, 14)],
            rolled);
    }

    [Fact]
    public void ComputePackedKeys_NullEmptyAndShortPolyline_ShouldBeEmpty()
    {
        Assert.Empty(ExploreTileCalculator.ComputePackedKeys(null, 17));
        Assert.Empty(ExploreTileCalculator.ComputePackedKeys("", 17));
        Assert.Empty(ExploreTileCalculator.ComputePackedKeys("?", 17)); // single decoded point
    }

    [Fact]
    public void ComputePackedKeys_LongJump_ShouldEmitNoCells()
    {
        // ~71 km between recorded points — paused GPS / data gap, not a traversed segment.
        var polyline = GeoSpatialFunctions.EncodePolyline(
        [
            new Coordinate(10.0, 50.0),
            new Coordinate(11.0, 50.0),
        ]);

        Assert.Empty(ExploreTileCalculator.ComputePackedKeys(polyline, 17));
    }

    [Fact]
    public void ComputePackedKeys_NormalSegment_ShouldEmitEndpointCells()
    {
        // ~350 m — well under the skip threshold.
        var start = new Coordinate(10.0, 50.0);
        var end = new Coordinate(10.005, 50.0);
        var polyline = GeoSpatialFunctions.EncodePolyline([start, end]);

        var startTile = SlippyTileCalculator.WGS84ToTileIndex(start, 17);
        var endTile = SlippyTileCalculator.WGS84ToTileIndex(end, 17);
        var keys = ExploreTileCalculator.ComputePackedKeys(polyline, 17);
        var tiles = keys.Select(k => ExploreTileCalculator.Unpack(k, 17)).ToList();

        Assert.Contains(startTile, tiles);
        Assert.Contains(endTile, tiles);
    }

    [Fact]
    public void ComputePackedKeys_Dda_ShouldIncludeCellCrossedWithNoEndpointInside()
    {
        // Endpoints fall in different z17 tiles on both axes; the straight segment
        // passes through intermediate tiles that contain neither endpoint.
        var start = new Coordinate(10.0, 50.0);
        var end = new Coordinate(10.008, 50.004); // ~725 m, under the threshold
        var polyline = GeoSpatialFunctions.EncodePolyline([start, end]);

        var startTile = SlippyTileCalculator.WGS84ToTileIndex(start, 17);
        var endTile = SlippyTileCalculator.WGS84ToTileIndex(end, 17);
        Assert.NotEqual(startTile, endTile);

        var tiles = ExploreTileCalculator.ComputePackedKeys(polyline, 17)
            .Select(k => ExploreTileCalculator.Unpack(k, 17))
            .ToList();
        var crossed = tiles.Where(t => t != startTile && t != endTile).ToList();

        Assert.NotEmpty(crossed);
        Assert.All(crossed, t =>
        {
            Assert.InRange(t.x, Math.Min(startTile.x, endTile.x), Math.Max(startTile.x, endTile.x));
            Assert.InRange(t.y, Math.Min(startTile.y, endTile.y), Math.Max(startTile.y, endTile.y));
        });
    }

    [Theory]
    [InlineData(26.48928, 46.36592, 5, 18, 11)]
    [InlineData(-60.26080, -18.13080, 7, 42, 70)]
    [InlineData(-72.62454, -6.16263, 13, 2443, 4236)]
    public void WGS84ToTileIndex_Regression_ShouldRemainUnchanged(double lon, double lat, int zoom, int expectedX, int expectedY)
    {
        // Guards the helper reused by ComputePackedKeys — its mapping must not drift.
        var tile = SlippyTileCalculator.WGS84ToTileIndex(new Coordinate(lon, lat), zoom);

        Assert.Equal(expectedX, tile.x);
        Assert.Equal(expectedY, tile.y);
    }
}
