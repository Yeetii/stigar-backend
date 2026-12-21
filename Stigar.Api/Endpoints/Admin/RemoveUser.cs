using Microsoft.AspNetCore.Mvc;
using Hangfire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Stigar.Core.Jobs;
using Stigar.Core.Logging;
using Stigar.Core.Services.Postgres;
using Stigar.Core.Services.StravaClient;

namespace Stigar.Api.Endpoints.Admin;

public class RemoveUser(
    IBackgroundJobClient jobs,
    IUserRepository usersRepository,
    AuthenticationApi authenticationApi,
    ILogger<RemoveUser> logger)
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) =>
        app.MapDelete("/api/manage/users/{userId}",
            (HttpContext context, [FromServices] RemoveUser endpoint, string userId) =>
                endpoint.Handle(context, userId, context.RequestAborted));

    public async Task<IResult> Handle(HttpContext context, string userId, CancellationToken cancellationToken)
    {
        // Revoke the Strava grant before the local row (and its refresh token) is deleted,
        // otherwise Strava keeps sending webhook events for an athlete we no longer know.
        try
        {
            var user = await usersRepository.GetById(userId, cancellationToken);
            if (!string.IsNullOrEmpty(user?.RefreshToken))
            {
                await authenticationApi.RevokeToken(user.RefreshToken, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not revoke Strava grant for user {UserId}", LogInput.Sanitize(userId));
        }

        jobs.EnqueueAccountDelete(new AccountDeleteJob { UserId = userId });
        return TypedResults.NoContent();
    }
}
