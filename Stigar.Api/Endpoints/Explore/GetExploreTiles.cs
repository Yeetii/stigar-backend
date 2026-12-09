using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Stigar.Api.Http;
using Stigar.Core.Geo;
using Stigar.Core.Models.Explore;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres;

namespace Stigar.Api.Endpoints.Explore;

/// <summary>
/// Serves the cached per-user Explorer/Squadrats overlay payload. The read path never computes
/// tiles: it returns the payload persisted by the explore tiles worker, falling back to an empty
/// payload so the frontend always receives the exact contract shape.
/// </summary>
public class GetExploreTiles(
    IExploreTileRepository tilesRepository,
    UserAuthenticationService userAuthService)
{
    public const int DefaultZoom = 14;
    private const int SquadratsZoom = 17;
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) =>
        app.MapGet("/api/explore/tiles/{userId}",
            (HttpContext context, [FromServices] GetExploreTiles endpoint, string userId) =>
                endpoint.Handle(context, userId, context.RequestAborted));

    public async Task<IResult> Handle(HttpContext context, string userId, CancellationToken cancellationToken)
    {
        var user = await userAuthService.GetUserFromSessionId(context.SessionId());
        if (user == null)
            return TypedResults.Unauthorized();

        if (!string.Equals(user.Id, userId, StringComparison.Ordinal))
            return TypedResults.StatusCode(StatusCodes.Status403Forbidden);

        var rawZoom = context.Request.Query["zoom"].ToString();
        if (!TryParseZoom(rawZoom, out var zoom))
            return TypedResults.BadRequest($"Invalid zoom '{rawZoom}'. Supported values: {DefaultZoom}, {SquadratsZoom}.");

        var cachedJson = await tilesRepository.GetPayloadAsync(userId, zoom, cancellationToken);
        if (string.IsNullOrEmpty(cachedJson))
            return TypedResults.Ok(ExplorePayloadBuilder.Build(Array.Empty<(int, int)>()));

        var payload = JsonSerializer.Deserialize<ExplorePayload>(cachedJson, PayloadOptions);
        return TypedResults.Ok(payload ?? ExplorePayloadBuilder.Build(Array.Empty<(int, int)>()));
    }

    /// <summary>Only z14 (Explorer) and z17 (Squadrats) grids are served; z14 is the default.</summary>
    public static bool TryParseZoom(string? raw, out int zoom)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            zoom = DefaultZoom;
            return true;
        }

        return int.TryParse(raw, out zoom) && zoom is DefaultZoom or SquadratsZoom;
    }
}
