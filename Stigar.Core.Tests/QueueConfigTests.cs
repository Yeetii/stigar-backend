using Stigar.Core.Constants;

namespace Stigar.Core.Tests;

public class QueueConfigTests
{
    /// <summary>
    /// The heavy worker serves queues in this order, so inserting a queue anywhere but the end
    /// would let new work steal workers from an existing queue. Pin the historical order and
    /// require the new explore-tiles queue to sort last, after scrapeRace.
    /// </summary>
    [Fact]
    public void AllQueues_KeepsExistingOrderAndAppendsUserExploreTilesJobs()
    {
        string[] expected =
        [
            "accountDeleteJobs",
            "activitiesfetchjobs",
            "activityDeleteJobs",
            "activityFetchJobs",
            "calculateSummitsJobs",
            "calculateVisitedAreasJobs",
            "calculateVisitedPathsJobs",
            "enrichAdminBoundaryJobs",
            "mistralScrape",
            "raceDiscoveryJobs",
            "scrapeRace",
            "userExploreTilesJobs",
        ];

        Assert.Equal(expected, QueueConfig.AllQueues);
    }
}
