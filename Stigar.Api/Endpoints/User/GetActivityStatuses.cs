using Microsoft.AspNetCore.Mvc;
using Stigar.Api.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using System.Net;
using Npgsql;
using Stigar.Core.Models;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres;
using Stigar.Core.Services.Postgres.Spatial;
using Stigar.Core.Services.Shards;

namespace Stigar.Api.Endpoints.User;

public class GetActivityStatuses
{
    private const int DefaultLimit = 10;
    private const int MaxLimit = 100;

    private readonly UserAuthenticationService _userAuthService;
    private readonly IActivityRepository _activitiesRepository;
    private readonly IPeakRepository? _peaksRepository;
    private readonly IProtectedAreaRepository? _protectedAreasRepository;
    private readonly IAdminBoundaryRepository? _adminBoundariesRepository;
    private readonly ShardFeatureClient? _shardFeatureClient;
    private readonly NpgsqlDataSource? _dataSource;

    // The discovery dependencies are optional so construction without a full host (unit tests)
    // keeps working; in the API host all of them are registered and always injected.
    public GetActivityStatuses(
        UserAuthenticationService userAuthService,
        IActivityRepository activitiesRepository,
        IPeakRepository? peaksRepository = null,
        IProtectedAreaRepository? protectedAreasRepository = null,
        IAdminBoundaryRepository? adminBoundariesRepository = null,
        ShardFeatureClient? shardFeatureClient = null,
        NpgsqlDataSource? dataSource = null)
    {
        _userAuthService = userAuthService;
        _activitiesRepository = activitiesRepository;
        _peaksRepository = peaksRepository;
        _protectedAreasRepository = protectedAreasRepository;
        _adminBoundariesRepository = adminBoundariesRepository;
        _shardFeatureClient = shardFeatureClient;
        _dataSource = dataSource;
    }

    private sealed record ActivityStatusDto(
        string ActivityId,
        string ActivityName,
        DateTime StartDateLocal,
        string? SummaryPolyline,
        ActivityProcessingStatus ProcessingStatus,
        string SportType,
        float? Distance,
        float? MovingTime,
        float? TotalElevationGain,
        NewDiscoveriesDto NewDiscoveries);

    private sealed record NewPeakDiscoveryDto(string? Name, float? Elevation);

    private sealed record NewPathDiscoveryDto(string? Name, string? Polyline);

    private sealed record NewAreaDiscoveryDto(string Name, string AreaType);

    private sealed record NewDiscoveriesDto(
        IReadOnlyList<NewPeakDiscoveryDto> Peaks,
        IReadOnlyList<NewPathDiscoveryDto> Paths,
        IReadOnlyList<NewAreaDiscoveryDto> Areas);

    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) =>
        app.MapGet("/api/activityStatuses", (HttpContext context, [FromServices] GetActivityStatuses endpoint) => endpoint.Handle(context));

    public async Task<IResult> Handle(HttpContext context)
    {
        var sessionId = context.SessionId();
        var user = await _userAuthService.GetUserFromSessionId(sessionId);
        if (user == null)
            return TypedResults.Unauthorized();

        var limit = ParseLimit(context.Request.Query["limit"]);
        var activities = (await _activitiesRepository.GetAllByUser(user.Id))
            .OrderByDescending(activity => activity.StartDateLocal)
            .Take(limit)
            .ToList();

        // Discoveries are computed only for the returned page; the attribution queries run once
        // per junction table (never per activity).
        var pageActivityIds = activities.Select(activity => activity.Id).ToArray();
        var discoveries = await GetNewDiscoveriesAsync(user.Id, pageActivityIds, context.RequestAborted);

        var statuses = activities
            .Select(activity =>
            {
                if (!discoveries.TryGetValue(activity.Id, out var newDiscoveries))
                    newDiscoveries = new ActivityNewDiscoveries([], [], []);

                return new ActivityStatusDto(
                    ActivityId: activity.Id,
                    ActivityName: activity.Name ?? string.Empty,
                    StartDateLocal: activity.StartDateLocal,
                    SummaryPolyline: activity.SummaryPolyline,
                    ProcessingStatus: activity.ProcessingStatus ?? new ActivityProcessingStatus(),
                    SportType: activity.SportType,
                    Distance: activity.Distance,
                    MovingTime: activity.MovingTime,
                    TotalElevationGain: activity.TotalElevationGain,
                    NewDiscoveries: ToDto(newDiscoveries));
            })
            .ToArray();

        return TypedResults.Ok(statuses);
    }

    private async Task<IReadOnlyDictionary<string, ActivityNewDiscoveries>> GetNewDiscoveriesAsync(
        string userId,
        IReadOnlyList<string> pageActivityIds,
        CancellationToken cancellationToken)
    {
        if (_dataSource is null || _shardFeatureClient is null
            || _peaksRepository is null || _protectedAreasRepository is null || _adminBoundariesRepository is null)
            return new Dictionary<string, ActivityNewDiscoveries>();

        return await ActivityNewDiscoveryResolver.ResolveAsync(
            _dataSource,
            _peaksRepository,
            _protectedAreasRepository,
            _adminBoundariesRepository,
            _shardFeatureClient,
            userId,
            pageActivityIds,
            cancellationToken);
    }

    private static NewDiscoveriesDto ToDto(ActivityNewDiscoveries discoveries) => new(
        discoveries.Peaks.Select(peak => new NewPeakDiscoveryDto(peak.Name, peak.Elevation)).ToArray(),
        discoveries.Paths.Select(path => new NewPathDiscoveryDto(path.Name, path.Polyline)).ToArray(),
        discoveries.Areas.Select(area => new NewAreaDiscoveryDto(area.Name, area.AreaType)).ToArray());

    public static int ParseLimit(string? rawLimit)
    {
        if (!int.TryParse(rawLimit, out var requestedLimit))
            return DefaultLimit;

        if (requestedLimit < 1)
            return 1;

        return requestedLimit > MaxLimit ? MaxLimit : requestedLimit;
    }
}
