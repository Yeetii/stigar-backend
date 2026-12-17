using Hangfire;
using Hangfire.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using StackExchange.Redis;
using Stigar.Core.Constants;
using Stigar.Core.Jobs;

namespace Stigar.Workers.Tests;

public class RecurringJobRegistrationTests
{
    [Theory]
    [InlineData("LOADING Redis is loading the dataset in memory", true)]
    [InlineData("ERR invalid command", false)]
    public async Task StartAsync_OnlyRetriesTransientRedisServerErrors(string message, bool retry)
    {
        var manager = new Mock<IRecurringJobManager>();
        var registration = manager.Setup(m => m.AddOrUpdate("probe", It.IsAny<Job>(),
            "0 0 * * *", It.IsAny<RecurringJobOptions>()));
        var attempts = 0;
        registration.Callback(() =>
        {
            if (++attempts == 1)
                throw new RedisServerException(message);
        });
        var service = new RecurringJobRegistrationHostedService([new ProbeRecurringJob()], manager.Object,
            NullLogger<RecurringJobRegistrationHostedService>.Instance);

        if (retry)
            await service.StartAsync(CancellationToken.None);
        else
            await Assert.ThrowsAsync<RedisServerException>(() => service.StartAsync(CancellationToken.None));

        Assert.Equal(retry ? 2 : 1, attempts);
    }

    [Fact]
    public async Task StartAsync_CancellationStopsRegistrationRetries()
    {
        using var cancellation = new CancellationTokenSource();
        var manager = new Mock<IRecurringJobManager>();
        manager.Setup(m => m.AddOrUpdate("probe", It.IsAny<Job>(), "0 0 * * *", It.IsAny<RecurringJobOptions>()))
            .Callback(() =>
            {
                cancellation.Cancel();
                throw new RedisServerException("LOADING Redis is loading the dataset in memory");
            });
        var service = new RecurringJobRegistrationHostedService([new ProbeRecurringJob()], manager.Object,
            NullLogger<RecurringJobRegistrationHostedService>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.StartAsync(cancellation.Token));
        manager.Verify(m => m.AddOrUpdate("probe", It.IsAny<Job>(), "0 0 * * *", It.IsAny<RecurringJobOptions>()), Times.Once);
    }

    [Fact]
    public async Task StartAsync_TargetsSharedDispatcherWithJobIdArgument()
    {
        var manager = new Mock<IRecurringJobManager>();
        Hangfire.Common.Job? captured = null;
        manager
            .Setup(m => m.AddOrUpdate(
                "probe",
                It.IsAny<Hangfire.Common.Job>(),
                "0 0 * * *",
                It.IsAny<RecurringJobOptions>()))
            .Callback<string, Hangfire.Common.Job, string, RecurringJobOptions>((_, job, _, _) => captured = job);

        var service = new RecurringJobRegistrationHostedService(
            [new ProbeRecurringJob()],
            manager.Object,
            NullLogger<RecurringJobRegistrationHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal(typeof(IRecurringJobDispatcher), captured!.Type);
        Assert.Equal(typeof(IRecurringJob).Assembly, captured!.Type.Assembly);
        Assert.Equal("probe", Assert.Single(captured.Args));
        Assert.Equal(AppConfig.RecurringJobsQueueName, captured!.Queue);
    }

    [Fact]
    public async Task StartAsync_RegistersEveryRecurringJobOnTheRecurringQueue()
    {
        var manager = new Mock<IRecurringJobManager>();
        var queues = new List<string?>();
        manager
            .Setup(m => m.AddOrUpdate(
                It.IsAny<string>(),
                It.IsAny<Hangfire.Common.Job>(),
                It.IsAny<string>(),
                It.IsAny<RecurringJobOptions>()))
            .Callback<string, Hangfire.Common.Job, string, RecurringJobOptions>(
                (_, job, _, _) => queues.Add(job.Queue));

        var service = new RecurringJobRegistrationHostedService(
            [new ProbeRecurringJob(), new SecondProbeRecurringJob()],
            manager.Object,
            NullLogger<RecurringJobRegistrationHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);

        Assert.Equal(2, queues.Count);
        Assert.All(queues, queue => Assert.Equal(AppConfig.RecurringJobsQueueName, queue));
    }
}
