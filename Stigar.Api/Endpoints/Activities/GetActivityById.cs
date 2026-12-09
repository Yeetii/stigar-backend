using Microsoft.AspNetCore.Mvc;
using Stigar.Api.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Stigar.Core.Models;
using Stigar.Core.Services;
using Stigar.Core.Services.Postgres;

namespace Stigar.Api.Endpoints.Activities;

/// <summary>
/// Returns one of the current user's activities as a single GeoJSON Feature — the same
/// item shape as GET /api/activities. A missing activity and another user's activity are
/// both 404 so ownership is never leaked; 401 when unauthenticated.
/// </summary>
public class GetActivityById(UserAuthenticationService _userAuthService, IActivityRepository _activitiesRepository)
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) =>
        app.MapGet("/api/activities/{id}",
            (HttpContext context, [FromServices] GetActivityById endpoint, string id) => endpoint.Handle(context, id));

    public async Task<IResult> Handle(HttpContext context, string id)
    {
        string? sessionId = context.SessionId();
        var user = await _userAuthService.GetUserFromSessionId(sessionId);
        if (user == default)
        {
            return TypedResults.Unauthorized();
        }

        var activity = await _activitiesRepository.GetById(id);

        // Activities without a polyline cannot be rendered as a feature; GET /api/activities
        // filters those rows out, so the single-activity endpoint reports them as 404 too.
        if (activity is null || activity.UserId != user.Id || string.IsNullOrWhiteSpace(activity.SummaryPolyline))
        {
            return TypedResults.NotFound();
        }

        return TypedResults.Ok(activity.ToFeature());
    }
}
