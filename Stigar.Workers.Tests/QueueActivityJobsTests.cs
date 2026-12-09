using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Moq;
using Stigar.Core.Constants;
using Stigar.Core.Jobs;
using Stigar.Core.Models;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres;
using Stigar.Core.Services.Postgres.Admin;

namespace Stigar.Workers.Tests;

public class QueueActivityJobsTests
{
    private const long Epoch = 1;

    [Fact]
    public async Task PollAndQueueAsync_LimitsPollToOneThousandActivities()
    {
        var jobs = new Mock<IBackgroundJobClient>();
        var activities = new Mock<IActivityRepository>();
        var queries = new Mock<IBackendAdminQueries>();
        var epochs = new Mock<IJobEpochService>();

        epochs.Setup(e => e.GetAsync(It.IsAny<JobEpochType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Epoch);
        queries.Setup(q => q.GetActivityIdsNeedingProcessing(
                It.IsAny<long>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var poller = new QueueActivityJobs(jobs.Object, activities.Object, queries.Object, epochs.Object);

        await poller.PollAndQueueAsync(CancellationToken.None);

        // One job of each type per activity, so this caps each type at 1000 per poll.
        queries.Verify(q => q.GetActivityIdsNeedingProcessing(
            It.IsAny<long>(), It.IsAny<long>(), It.IsAny<long>(), 1000, It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PollAndQueueAsync_ReadsExploreTilesEpochAndPassesItToPendingQuery()
    {
        var jobs = new Mock<IBackgroundJobClient>();
        var activities = new Mock<IActivityRepository>();
        var queries = new Mock<IBackendAdminQueries>();
        var epochs = new Mock<IJobEpochService>();

        epochs.Setup(e => e.GetAsync(It.IsAny<JobEpochType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Epoch);
        epochs.Setup(e => e.GetAsync(JobEpochType.ActivityExploreTiles, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        queries.Setup(q => q.GetActivityIdsNeedingProcessing(
                It.IsAny<long>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var poller = new QueueActivityJobs(jobs.Object, activities.Object, queries.Object, epochs.Object);

        await poller.PollAndQueueAsync(CancellationToken.None);

        epochs.Verify(e => e.GetAsync(JobEpochType.ActivityExploreTiles, It.IsAny<CancellationToken>()), Times.Once);
        queries.Verify(q => q.GetActivityIdsNeedingProcessing(
            Epoch, Epoch, Epoch, 1000, 42, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void JobEpochKeys_ActivityExploreTiles_UsesStableKeyInAllMappings()
    {
        Assert.Equal("activity.exploreTiles", JobEpochKeys.ActivityExploreTiles);
        Assert.Equal(JobEpochKeys.ActivityExploreTiles, JobEpochKeys.For(JobEpochType.ActivityExploreTiles));
        Assert.True(JobEpochKeys.TryParse(JobEpochKeys.ActivityExploreTiles, out var parsed));
        Assert.Equal(JobEpochType.ActivityExploreTiles, parsed);
        Assert.Contains(JobEpochKeys.ActivityExploreTiles, JobEpochKeys.All);
    }

    [Fact]
    public void ShouldQueueAnyStage_ReturnsTrue_WhenProcessingStatusIsMissing()
    {
        var activity = CreateActivity();

        Assert.True(ShouldQueueAnyStage(activity));
    }

    [Fact]
    public void ShouldQueueAnyStage_ReturnsTrue_WhenNoStagesHaveRunYet()
    {
        var activity = CreateActivity();
        activity.ProcessingStatus = new ActivityProcessingStatus();

        Assert.True(ShouldQueueAnyStage(activity));
    }

    [Fact]
    public void ShouldQueueAnyStage_ReturnsTrue_WhenAnyStageHasAlreadyRunButOthersRemain()
    {
        var activity = CreateActivity();
        activity.ProcessingStatus = new ActivityProcessingStatus { VisitedAreasEpoch = Epoch };

        Assert.True(ShouldQueueAnyStage(activity));
    }

    [Fact]
    public void ShouldQueueAnyStage_ReturnsFalse_WhenAllStagesHaveRun()
    {
        var activity = CreateActivity();
        activity.ProcessingStatus = new ActivityProcessingStatus
        {
            SummitedPeaksEpoch = Epoch,
            VisitedPathsEpoch = Epoch,
            VisitedAreasEpoch = Epoch,
            ExploreTilesEpoch = Epoch,
        };

        Assert.False(ShouldQueueAnyStage(activity));
    }

    [Fact]
    public void ShouldQueueAnyStage_ReturnsTrue_WhenCurrentEpochHasBeenBumped()
    {
        var activity = CreateActivity();
        activity.ProcessingStatus = new ActivityProcessingStatus
        {
            SummitedPeaksEpoch = Epoch,
            VisitedPathsEpoch = Epoch,
            VisitedAreasEpoch = Epoch,
            ExploreTilesEpoch = Epoch,
        };

        Assert.True(ShouldQueueAnyStage(activity, Epoch + 1));
    }

    [Fact]
    public void ShouldQueueSummits_ReturnsFalse_WhenSummitsAlreadyProcessed()
    {
        var activity = CreateActivity();
        activity.ProcessingStatus = new ActivityProcessingStatus { SummitedPeaksEpoch = Epoch };

        Assert.False(QueueActivityJobs.ShouldQueueSummits(activity, Epoch));
        Assert.True(QueueActivityJobs.ShouldQueueVisitedPaths(activity, Epoch));
        Assert.True(QueueActivityJobs.ShouldQueueVisitedAreas(activity, Epoch));
    }

    [Fact]
    public void ShouldQueueVisitedPaths_ReturnsFalse_WhenVisitedPathsAlreadyProcessed()
    {
        var activity = CreateActivity();
        activity.ProcessingStatus = new ActivityProcessingStatus { VisitedPathsEpoch = Epoch };

        Assert.True(QueueActivityJobs.ShouldQueueSummits(activity, Epoch));
        Assert.False(QueueActivityJobs.ShouldQueueVisitedPaths(activity, Epoch));
        Assert.True(QueueActivityJobs.ShouldQueueVisitedAreas(activity, Epoch));
    }

    [Fact]
    public void ShouldQueueVisitedAreas_ReturnsFalse_WhenVisitedAreasAlreadyProcessed()
    {
        var activity = CreateActivity();
        activity.ProcessingStatus = new ActivityProcessingStatus { VisitedAreasEpoch = Epoch };

        Assert.True(QueueActivityJobs.ShouldQueueSummits(activity, Epoch));
        Assert.True(QueueActivityJobs.ShouldQueueVisitedPaths(activity, Epoch));
        Assert.False(QueueActivityJobs.ShouldQueueVisitedAreas(activity, Epoch));
    }

    [Fact]
    public void ShouldQueueExploreTiles_ReturnsTrue_WhenNeverProcessed()
    {
        var missingStatus = CreateActivity();
        var emptyStatus = CreateActivity();
        emptyStatus.ProcessingStatus = new ActivityProcessingStatus();

        Assert.True(QueueActivityJobs.ShouldQueueExploreTiles(missingStatus, Epoch));
        Assert.True(QueueActivityJobs.ShouldQueueExploreTiles(emptyStatus, Epoch));
    }

    [Fact]
    public void ShouldQueueExploreTiles_ReturnsFalse_WhenAlreadyProcessedAtCurrentEpoch()
    {
        var activity = CreateActivity();
        activity.ProcessingStatus = new ActivityProcessingStatus { ExploreTilesEpoch = Epoch };

        Assert.False(QueueActivityJobs.ShouldQueueExploreTiles(activity, Epoch));
        Assert.True(QueueActivityJobs.ShouldQueueExploreTiles(activity, Epoch + 1));
    }

    [Fact]
    public void ShouldQueueExploreTiles_ReturnsFalse_WhenSportTypeIsExcluded()
    {
        Assert.False(QueueActivityJobs.ShouldQueueExploreTiles(CreateActivity(SportTypes.VIRTUAL_RUN), Epoch));
        Assert.True(QueueActivityJobs.ShouldQueueExploreTiles(CreateActivity(), Epoch));
    }

    [Fact]
    public void ShouldQueueExploreTiles_UsesVisitedAreasExclusions_NotVisitedPathsExclusions()
    {
        // Explore tiles record physical presence, so skiing stays in like visited areas even
        // though it is excluded from visited paths.
        var skiing = CreateActivity(SportTypes.ALPINE_SKIING);

        Assert.True(QueueActivityJobs.ShouldQueueExploreTiles(skiing, Epoch));
        Assert.True(QueueActivityJobs.ShouldQueueVisitedAreas(skiing, Epoch));
        Assert.False(QueueActivityJobs.ShouldQueueVisitedPaths(skiing, Epoch));
    }

    [Fact]
    public async Task Run_EnqueuesExploreTilesAlongsideExistingStages()
    {
        var jobs = new Mock<IBackgroundJobClient>();
        var activities = new Mock<IActivityRepository>();
        var queries = new Mock<IBackendAdminQueries>();
        var activity = CreateActivity();

        await new QueueActivityJobs(jobs.Object, activities.Object, queries.Object, new Mock<IJobEpochService>().Object)
            .Run([activity], Epoch, Epoch, Epoch, Epoch, CancellationToken.None);

        jobs.Verify(j => j.Create(It.Is<Job>(job =>
                job.Queue == QueueConfig.UserExploreTilesJobs.ToLowerInvariant()
                && job.Method.Name == "ExecuteAsync"),
            It.IsAny<IState>()), Times.Once);
        jobs.Verify(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Exactly(4));
        queries.Verify(q => q.MarkActivitiesEnqueued(
            It.Is<IReadOnlyCollection<string>>(ids => ids.Contains(activity.Id)),
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Run_MarksExploreTilesProcessedWhenSportTypeIsExcluded()
    {
        var jobs = new Mock<IBackgroundJobClient>();
        var activities = new Mock<IActivityRepository>();
        var queries = new Mock<IBackendAdminQueries>();
        var activity = CreateActivity(SportTypes.VIRTUAL_RUN);

        await new QueueActivityJobs(jobs.Object, activities.Object, queries.Object, new Mock<IJobEpochService>().Object)
            .Run([activity], Epoch, Epoch, Epoch, Epoch, CancellationToken.None);

        activities.Verify(a => a.UpdateProcessingStatus(
            activity.Id,
            It.Is<ActivityProcessingStatus?>(status => status != null
                && status.ExploreTilesEpoch == long.MaxValue
                && status.ExploreTilesDoneAtUtc.HasValue
                && status.SportTypeExcluded),
            It.IsAny<CancellationToken>()), Times.Once);
        jobs.Verify(j => j.Create(It.Is<Job>(job =>
            job.Queue == QueueConfig.UserExploreTilesJobs.ToLowerInvariant()),
            It.IsAny<IState>()), Times.Never);
    }

    private static Activity CreateActivity(string? sportType = null) => new()
    {
        Id = "activity-1",
        UserId = "user-1",
        Name = "Test Activity",
        SportType = sportType ?? SportTypes.RUN,
        StartDate = DateTime.UtcNow,
        StartDateLocal = DateTime.UtcNow,
    };

    private static bool ShouldQueueAnyStage(Activity activity, long epoch = Epoch)
        => QueueActivityJobs.ShouldQueueSummits(activity, epoch)
            || QueueActivityJobs.ShouldQueueVisitedPaths(activity, epoch)
            || QueueActivityJobs.ShouldQueueVisitedAreas(activity, epoch)
            || QueueActivityJobs.ShouldQueueExploreTiles(activity, epoch);
}
