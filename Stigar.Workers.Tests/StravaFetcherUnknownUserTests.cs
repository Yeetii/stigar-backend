using System.Net;
using System.Text;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stigar.Core.Jobs;
using Stigar.Core.Models;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres;
using Stigar.Core.Services.StravaClient;
using Stigar.Workers;

namespace Stigar.Workers.Tests;

public class StravaFetcherUnknownUserTests
{
    [Fact]
    public async Task ActivityFetcher_UnknownUser_ReturnsWithoutCallingStrava()
    {
        var users = new Mock<IUserRepository>();
        users
            .Setup(r => r.GetById("41798795", It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);
        var activities = new Mock<IActivityRepository>();
        var handler = new RecordingHandler();
        var logger = new CapturingLogger();
        var fetcher = CreateActivityFetcher(users, activities, handler, logger);

        await fetcher.ExecuteAsync(
            new ActivityFetchJob { UserId = "41798795", ActivityId = "activity-1" },
            CancellationToken.None);

        Assert.Empty(handler.Requests);
        Assert.Equal(0, handler.CallCount);
        activities.VerifyNoOtherCalls();
        users.Verify(r => r.GetById("41798795", It.IsAny<CancellationToken>()), Times.Once);
        users.VerifyNoOtherCalls();
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("41798795"));
    }

    [Fact]
    public async Task ActivityFetcher_KnownUser_StillCallsStrava()
    {
        var user = new User
        {
            Id = "456",
            RefreshToken = "refresh-token",
            AccessToken = "valid-token",
            TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
        };
        var users = new Mock<IUserRepository>();
        users
            .Setup(r => r.GetById("456", It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
        var activities = new Mock<IActivityRepository>();
        activities
            .Setup(r => r.GetById("activity-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Activity?)null);
        var handler = new RecordingHandler(HttpStatusCode.NotFound);
        var fetcher = CreateActivityFetcher(users, activities, handler, new CapturingLogger());

        await fetcher.ExecuteAsync(
            new ActivityFetchJob { UserId = "456", ActivityId = "activity-1" },
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://www.strava.com/api/v3/activities/activity-1", request.RequestUri?.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal("valid-token", request.Headers.Authorization?.Parameter);
    }

    [Fact]
    public async Task ActivitiesFetcher_UnknownUser_ReturnsWithoutCallingStrava()
    {
        var users = new Mock<IUserRepository>();
        users
            .Setup(r => r.GetById("41798795", It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);
        var activities = new Mock<IActivityRepository>();
        var jobs = new Mock<IBackgroundJobClient>();
        var handler = new RecordingHandler();
        var logger = new CapturingLogger();
        var fetcher = CreateActivitiesFetcher(users, activities, jobs, handler, logger);

        await fetcher.ExecuteAsync(
            new ActivitiesFetchJob { UserId = "41798795", Page = 1 },
            CancellationToken.None);

        Assert.Empty(handler.Requests);
        Assert.Equal(0, handler.CallCount);
        activities.VerifyNoOtherCalls();
        jobs.VerifyNoOtherCalls();
        users.Verify(r => r.GetById("41798795", It.IsAny<CancellationToken>()), Times.Once);
        users.VerifyNoOtherCalls();
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("41798795"));
    }

    private static StravaActivityFetcher CreateActivityFetcher(
        Mock<IUserRepository> users,
        Mock<IActivityRepository> activities,
        HttpMessageHandler handler,
        ILogger logger)
    {
        var http = CreateStravaClient(handler);
        var activitiesApi = new ActivitiesApi(http);
        var tokenService = CreateTokenService(users, handler);
        var syncStatus = new UserSyncStatusService(users.Object, activities.Object);
        return new StravaActivityFetcher(
            new LoggerAdapter<StravaActivityFetcher>(logger as CapturingLogger ?? new CapturingLogger()),
            activitiesApi,
            activities.Object,
            users.Object,
            tokenService,
            syncStatus);
    }

    private static StravaActivitiesFetcher CreateActivitiesFetcher(
        Mock<IUserRepository> users,
        Mock<IActivityRepository> activities,
        Mock<IBackgroundJobClient> jobs,
        HttpMessageHandler handler,
        ILogger logger)
    {
        var activitiesApi = new ActivitiesApi(CreateStravaClient(handler));
        var tokenService = CreateTokenService(users, handler);
        var syncStatus = new UserSyncStatusService(users.Object, activities.Object);
        return new StravaActivitiesFetcher(
            new LoggerAdapter<StravaActivitiesFetcher>(logger as CapturingLogger ?? new CapturingLogger()),
            activitiesApi,
            activities.Object,
            users.Object,
            tokenService,
            jobs.Object,
            syncStatus);
    }

    private static HttpClient CreateStravaClient(HttpMessageHandler handler) =>
        new(handler) { BaseAddress = new Uri("https://www.strava.com/api/v3/") };

    private static StravaTokenService CreateTokenService(
        Mock<IUserRepository> users,
        HttpMessageHandler handler)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["StravaClientSecret"] = "test-secret" })
            .Build();
        var authApi = new AuthenticationApi(new HttpClient(handler), configuration);
        return new StravaTokenService(NullLogger<StravaTokenService>.Instance, authApi, users.Object);
    }

    private sealed class LoggerAdapter<T>(CapturingLogger inner) : ILogger<T>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }

    private sealed class RecordingHandler(HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            });
        }
    }
}
