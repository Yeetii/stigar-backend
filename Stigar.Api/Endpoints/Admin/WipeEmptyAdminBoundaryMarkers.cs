using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Stigar.Api.Http;
using Stigar.Core.Services.Postgres.Admin;

namespace Stigar.Api.Endpoints.Admin;

public class WipeEmptyAdminBoundaryMarkers(
    IOsmFeatureAdminQueries adminQueries,
    IConfiguration configuration,
    ILogger<WipeEmptyAdminBoundaryMarkers> logger)
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) =>
        app.MapDelete("/api/manage/adminBoundaries/emptyMarkers",
            (HttpContext context, [FromServices] WipeEmptyAdminBoundaryMarkers endpoint) => endpoint.Handle(context));

    public async Task<IResult> Handle(HttpContext context)
    {
        if (!context.IsAdminAuthorized(configuration))
            return TypedResults.Unauthorized();

        var adminLevelParam = context.Request.Query["adminLevel"].ToString();
        int? adminLevel = null;
        if (!string.IsNullOrWhiteSpace(adminLevelParam))
        {
            if (!int.TryParse(adminLevelParam, out var parsedLevel))
                return TypedResults.BadRequest($"Invalid adminLevel '{adminLevelParam}'.");

            adminLevel = parsedLevel;
            logger.LogInformation(
                "Wiping adminBoundary tile-query markers for adminLevel={AdminLevel}",
                parsedLevel);
        }

        var deleted = adminLevel.HasValue
            ? await adminQueries.DeleteOsmTileQueriesAsync(adminLevel.Value)
            : await adminQueries.DeleteOsmTileQueriesAsync();

        return TypedResults.Ok(deleted);
    }
}
