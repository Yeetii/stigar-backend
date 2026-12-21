using System.Net;
using Hangfire.Common;
using Hangfire.States;
using Hangfire;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stigar.Api.Endpoints.Admin;
using Stigar.Core.Constants;
using Stigar.Core.Models;
using Stigar.Core.Services.Postgres;
using Stigar.Core.Services.StravaClient;

namespace Stigar.Workers.Tests;

public class RemoveUserEndpointTests
{
    [Fact]
    public async Task Handle_UserWithRefreshToken_RevokesStravaGrantAndQueuesDelete()
    {
        var user = new User { Id = "user-1", RefreshToken = "refresh-token-abc" };
        var users = CreateUsersRepository(user);
        var jobs = new Mock<IBackgroundJobClient>();
        var handler = new CapturingHandler();
        var endpoint = CreateEndpoint(users, jobs.Object, handler);

        var result = await endpoint.Handle(new DefaultHttpContext(), "user-1", CancellationToken.None);

        Assert.Equal(StatusCodes.Status204NoContent, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.NotNull(handler.Request);
        Assert.Equal(HttpMethod.Post, handler.Request.Method);
        Assert.Equal("https://www.strava.com/oauth/revoke", handler.Request.RequestUri?.ToString());
        Assert.Contains("token=refresh-token-abc", handler.Body);
        Assert.Contains("token_type_hint=refresh_token", handler.Body);
        jobs.Verify(j => j.Create(It.Is<Job>(job =>
            job.Method.Name == "ExecuteAsync" && job.Queue == QueueConfig.AccountDeleteJobs.ToLowerInvariant()),
            It.IsAny<IState>()), Times.Once);
    }

    [Fact]
    public async Task Handle_UnknownUser_QueuesDeleteWithoutCallingStrava()
    {
        var users = CreateUsersRepository(null);
        var jobs = new Mock<IBackgroundJobClient>();
        var handler = new CapturingHandler();
        var endpoint = CreateEndpoint(users, jobs.Object, handler);

        var result = await endpoint.Handle(new DefaultHttpContext(), "user-1", CancellationToken.None);

        Assert.Equal(StatusCodes.Status204NoContent, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(0, handler.CallCount);
        jobs.Verify(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Once);
    }

    [Fact]
    public async Task Handle_WhenStravaRevokeFails_StillQueuesDelete()
    {
        var user = new User { Id = "user-1", RefreshToken = "refresh-token-abc" };
        var users = CreateUsersRepository(user);
        var jobs = new Mock<IBackgroundJobClient>();
        var endpoint = CreateEndpoint(users, jobs.Object, new ThrowingHandler());

        var result = await endpoint.Handle(new DefaultHttpContext(), "user-1", CancellationToken.None);

        Assert.Equal(StatusCodes.Status204NoContent, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        jobs.Verify(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Once);
    }

    private static Mock<IUserRepository> CreateUsersRepository(User? user)
    {
        var users = new Mock<IUserRepository>();
        users
            .Setup(r => r.GetById(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
        return users;
    }

    private static RemoveUser CreateEndpoint(
        Mock<IUserRepository> users,
        IBackgroundJobClient jobs,
        HttpMessageHandler handler)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["StravaClientSecret"] = "test-secret" })
            .Build();
        var authApi = new AuthenticationApi(new HttpClient(handler), configuration);
        return new RemoveUser(jobs, users.Object, authApi, NullLogger<RemoveUser>.Instance);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }
        public int CallCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new HttpRequestException("Strava unavailable");
    }
}
