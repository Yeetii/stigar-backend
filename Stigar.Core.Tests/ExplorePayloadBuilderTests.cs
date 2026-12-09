using System.Text.Json;
using Stigar.Core.Geo;
using Stigar.Core.Models.Explore;

namespace Stigar.Core.Tests;

public class ExplorePayloadBuilderTests
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Build_EmptyInput_ShouldReturnEmptyListsAndZeroedSquare()
    {
        var payload = ExplorePayloadBuilder.Build([]);

        Assert.Empty(payload.Tiles);
        Assert.Empty(payload.Cluster);
        Assert.Empty(payload.RestCluster);
        Assert.Equal(new ExploreSquareDto(0, 0, 0, 0), payload.Square);
    }

    [Fact]
    public void Build_ShouldSortAndDeduplicateTilesByXThenY()
    {
        var payload = ExplorePayloadBuilder.Build([(3, 1), (1, 2), (1, 1), (2, 1), (3, 1)]);

        Assert.Equal(
            [new ExploreTileDto(1, 1), new ExploreTileDto(1, 2), new ExploreTileDto(2, 1), new ExploreTileDto(3, 1)],
            payload.Tiles);
    }

    [Fact]
    public void Build_ShouldFindLargestFullSquare_20By20()
    {
        var cells = new List<(int x, int y)>();
        for (var x = 100; x < 120; x++)
            for (var y = 200; y < 220; y++)
                cells.Add((x, y));
        cells.Add((500, 500)); // noise outside the block

        var payload = ExplorePayloadBuilder.Build(cells);

        Assert.Equal(new ExploreSquareDto(100, 200, 119, 219), payload.Square);
    }

    [Fact]
    public void Build_SquareTieBreak_ShouldPickSmallestX1ThenY1()
    {
        var cells = new List<(int x, int y)>();
        AddSquare(cells, 10, 20, 3); // same x1, larger y1
        AddSquare(cells, 5, 30, 3); // smallest x1 wins
        AddSquare(cells, 2, 40, 3); // even smaller x1, should win

        var payload = ExplorePayloadBuilder.Build(cells);

        Assert.Equal(new ExploreSquareDto(2, 40, 4, 42), payload.Square);
    }

    [Fact]
    public void Build_SquareTieBreakSameX1_ShouldPickSmallestY1()
    {
        var cells = new List<(int x, int y)>();
        AddSquare(cells, 10, 20, 3);
        AddSquare(cells, 10, 10, 3);

        var payload = ExplorePayloadBuilder.Build(cells);

        Assert.Equal(new ExploreSquareDto(10, 10, 12, 12), payload.Square);
    }

    [Fact]
    public void Build_ShouldSeparateLargestClusterFromRestCluster()
    {
        var largest = new List<(int x, int y)> { (0, 0), (1, 0), (2, 0), (2, 1) };
        var second = new List<(int x, int y)> { (10, 10), (11, 10), (10, 11) };
        var single = new List<(int x, int y)> { (20, 20) };
        var cells = largest.Concat(second).Concat(single).Reverse().ToList(); // unsorted input

        var payload = ExplorePayloadBuilder.Build(cells);

        Assert.Equal(
            [new ExploreTileDto(0, 0), new ExploreTileDto(1, 0), new ExploreTileDto(2, 0), new ExploreTileDto(2, 1)],
            payload.Cluster);
        Assert.Equal(
            [new ExploreTileDto(10, 10), new ExploreTileDto(10, 11), new ExploreTileDto(11, 10), new ExploreTileDto(20, 20)],
            payload.RestCluster);
        Assert.Equal(8, payload.Tiles.Count);
    }

    [Fact]
    public void Build_LargeGrid_ShouldHandleTensOfThousandsOfCells()
    {
        var cells = new List<(int x, int y)>(22_500);
        for (var x = 0; x < 150; x++)
            for (var y = 0; y < 150; y++)
                cells.Add((x, y));
        cells.Reverse(); // feed unsorted input

        var payload = ExplorePayloadBuilder.Build(cells);

        Assert.Equal(new ExploreSquareDto(0, 0, 149, 149), payload.Square);
        Assert.Equal(22_500, payload.Tiles.Count);
        Assert.Equal(22_500, payload.Cluster.Count);
        Assert.Empty(payload.RestCluster);
    }

    [Fact]
    public void Build_ShouldSerializeExactFrontendCamelCaseShape()
    {
        var payload = new ExplorePayload
        {
            Tiles = [new ExploreTileDto(8833, 4945)],
            Square = new ExploreSquareDto(8777, 4423, 8796, 4442),
            Cluster = [new ExploreTileDto(8802, 4437)],
            RestCluster = [new ExploreTileDto(8833, 4945)],
        };

        var json = JsonSerializer.Serialize(payload, WebJsonOptions);

        Assert.Equal(
            "{\"tiles\":[{\"x\":8833,\"y\":4945}],\"square\":{\"x1\":8777,\"y1\":4423,\"x2\":8796,\"y2\":4442},\"cluster\":[{\"x\":8802,\"y\":4437}],\"restCluster\":[{\"x\":8833,\"y\":4945}]}",
            json);
    }

    [Fact]
    public void Build_EmptyPayload_ShouldSerializeEmptyArraysAndZeroedSquare()
    {
        var json = JsonSerializer.Serialize(new ExplorePayload(), WebJsonOptions);

        Assert.Equal(
            "{\"tiles\":[],\"square\":{\"x1\":0,\"y1\":0,\"x2\":0,\"y2\":0},\"cluster\":[],\"restCluster\":[]}",
            json);
    }

    private static void AddSquare(List<(int x, int y)> cells, int x1, int y1, int size)
    {
        for (var x = x1; x < x1 + size; x++)
            for (var y = y1; y < y1 + size; y++)
                cells.Add((x, y));
    }
}
