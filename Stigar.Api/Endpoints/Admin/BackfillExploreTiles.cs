using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Stigar.Api.Http;
using Stigar.Core.Jobs;

namespace Stigar.Api.Endpoints.Admin;

/// <summary>
/// Bumps the ActivityExploreTiles epoch so the existing five-minute poll enqueues every activity
/// for a full per-user tiles rebuild. No rows are rewritten inline.
/// </summary>
public class BackfillExploreTiles(
    IJobEpochService epochs,
    IConfiguration configuration,
    ILogger<BackfillExploreTiles> logger)
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) =>
        app.MapPost("/api/admin/explore/backfill",
            (HttpContext context, [FromServices] BackfillExploreTiles endpoint) =>
                endpoint.Handle(context, context.RequestAborted));

    public async Task<IResult> Handle(HttpContext context, CancellationToken cancellationToken)
    {
        if (!context.IsAdminAuthorized(configuration))
            return TypedResults.Unauthorized();

        var epoch = await epochs.BumpAsync(JobEpochType.ActivityExploreTiles, cancellationToken);
        logger.LogInformation("Bumped ActivityExploreTiles epoch to {Epoch} for full backfill", epoch);
        return TypedResults.Ok(new { epoch });
    }
}
