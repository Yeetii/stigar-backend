namespace Stigar.Core.Models.Explore;

public class ExplorePayload
{
    public List<ExploreTileDto> Tiles { get; set; } = [];
    public ExploreSquareDto Square { get; set; } = new(0, 0, 0, 0);
    public List<ExploreTileDto> Cluster { get; set; } = [];
    public List<ExploreTileDto> RestCluster { get; set; } = [];
}
