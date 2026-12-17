using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Stigar.Api.Http;

namespace Stigar.Api.Endpoints.Admin;

/// <summary>Rejects the legacy queue wipe rather than leaving durable jobs stranded.</summary>
public class WipeHangfireQueue(IConfiguration configuration)
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) =>
        app.MapDelete("/api/manage/queues/{queueName}",
            (HttpContext context, [FromServices] WipeHangfireQueue endpoint) => endpoint.Handle(context));

    public IResult Handle(HttpContext context)
    {
        if (!context.IsAdminAuthorized(configuration))
            return TypedResults.Unauthorized();

        return TypedResults.Problem(
            detail: "Bulk queue wipe is disabled because it can strand durable Hangfire jobs.",
            statusCode: StatusCodes.Status409Conflict);
    }
}
