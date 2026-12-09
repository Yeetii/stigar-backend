using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Stigar.Api.Endpoints.Activities;
using Stigar.Core.Models;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres;

namespace Stigar.Workers.Tests;

/// <summary>
/// Covers GET /api/activities/{id}: session authentication, owner scoping (another
/// user's activity must look exactly like a missing one), and the single GeoJSON
/// Feature happy path. The tests run against a real in-process HTTP host so the
/// wire shape (same item shape as GET /api/activities) is asserted end to end.
/// </summary>
public class GetActivityByIdTests : IAsyncLifetime
{
    private const string SessionId = "session-123";
    private const string UserId = "user-1";

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private readonly Mock<IActivityRepository> _activitiesRepository = new();

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddLogging();
        // Minimal APIs serialize TypedResults with the HTTP JsonOptions, exactly like
        // Program.cs does in production — without the converters BAMCIS types emit
        // enum numbers and { "value": ... } ids instead of valid GeoJSON.
        builder.Services.ConfigureHttpJsonOptions(options => GeoJsonJsonOptions.Configure(options.SerializerOptions));
        builder.Services.AddSingleton(CreateUserAuthenticationService());
        builder.Services.AddSingleton(_activitiesRepository.Object);
        builder.Services.AddTransient<GetActivityById>();

        _app = builder.Build();
        GetActivityById.Map(_app);
        _app.Urls.Add("http://127.0.0.1:0");
        await _app.StartAsync();

        var addresses = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses;
        _client = new HttpClient { BaseAddress = new Uri(addresses.Single()) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task WithoutSession_ReturnsUnauthorized()
    {
        var response = await _client.GetAsync("/api/activities/activity-1");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        _activitiesRepository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task WhenActivityIsMissing_Returns404()
    {
        _activitiesRepository
            .Setup(r => r.GetById("activity-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Activity?)null);

        var response = await _client.SendAsync(CreateAuthenticatedRequest("/api/activities/activity-1"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WhenActivityBelongsToAnotherUser_Returns404WithoutLeaking()
    {
        _activitiesRepository
            .Setup(r => r.GetById("activity-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateActivity(userId: "user-2"));

        var response = await _client.SendAsync(CreateAuthenticatedRequest("/api/activities/activity-1"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WhenActivityHasNoSummaryPolyline_Returns404()
    {
        var activity = CreateActivity(UserId);
        activity.SummaryPolyline = null;
        _activitiesRepository
            .Setup(r => r.GetById("activity-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(activity);

        var response = await _client.SendAsync(CreateAuthenticatedRequest("/api/activities/activity-1"));

        // ToFeature() cannot build a feature without a polyline; GET /api/activities
        // silently filters such rows, so the single-activity endpoint reports 404.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task WhenOwnedActivity_ReturnsSingleGeoJsonFeature()
    {
        _activitiesRepository
            .Setup(r => r.GetById("activity-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateActivity(UserId));

        var response = await _client.SendAsync(CreateAuthenticatedRequest("/api/activities/activity-1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.Equal("Feature", root.GetProperty("type").GetString());
        Assert.Equal("activity-1", root.GetProperty("id").GetString());
        Assert.Equal("LineString", root.GetProperty("geometry").GetProperty("type").GetString());
        Assert.Equal(3, root.GetProperty("geometry").GetProperty("coordinates").GetArrayLength());

        var properties = root.GetProperty("properties");
        Assert.Equal("activity-1", properties.GetProperty("id").GetString());
        Assert.Equal("user-1", properties.GetProperty("userId").GetString());
        Assert.Equal("Morning run", properties.GetProperty("name").GetString());
        Assert.Equal("TrailRun", properties.GetProperty("sportType").GetString());
        Assert.Equal(12345f, properties.GetProperty("movingTime").GetSingle(), 5);
    }

    private static HttpRequestMessage CreateAuthenticatedRequest(string uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("Cookie", $"session={SessionId}");
        return request;
    }

    private static Activity CreateActivity(string userId) => new()
    {
        Id = "activity-1",
        UserId = userId,
        Name = "Morning run",
        SportType = "TrailRun",
        StartDate = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc),
        StartDateLocal = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc),
        SummaryPolyline = "_p~iF~ps|U_ulLnnqC_mqNvxq`@",
        MovingTime = 12345,
    };

    private static UserAuthenticationService CreateUserAuthenticationService()
    {
        var sessions = new Mock<ISessionRepository>();
        sessions
            .Setup(r => r.GetById(SessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Session { Id = SessionId, UserId = UserId });

        var users = new Mock<IUserRepository>();
        users
            .Setup(r => r.GetById(UserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new User { Id = UserId, UserName = "user-1" });

        return new UserAuthenticationService(users.Object, sessions.Object);
    }
}
