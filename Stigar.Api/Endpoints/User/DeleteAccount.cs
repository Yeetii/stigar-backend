using Microsoft.AspNetCore.Mvc;
using Stigar.Api.Http;
using Hangfire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Stigar.Core.Jobs;
using Stigar.Core.Logging;
using Stigar.Core.Services;

namespace Stigar.Api.Endpoints.User;

public class DeleteAccount(
    UserAuthenticationService _userAuthService,
    IBackgroundJobClient jobs,
    Stigar.Core.Services.StravaClient.AuthenticationApi _authApi,
    ILogger<DeleteAccount> _logger)
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) =>
        app.MapMethods("/api/account", ["DELETE", "OPTIONS"],
            (HttpContext context, [FromServices] DeleteAccount endpoint) => endpoint.Handle(context, context.RequestAborted));

    public async Task<IResult> Handle(HttpContext context, CancellationToken cancellationToken)
    {
        if (context.IsOptionsRequest())
            return TypedResults.NoContent();

        var user = await _userAuthService.GetUserFromSessionId(context.SessionId());
        if (user == null)
            return TypedResults.Unauthorized();

        // Revoke the Strava grant before enqueuing local deletion. Best effort:
        // a revoked or unreachable Strava must never stop us deleting locally.
        // If revocation fails, the grant survives and Strava keeps sending webhook
        // events for this athlete; the fetch workers now ignore unknown users.
        try
        {
            if (!string.IsNullOrEmpty(user.RefreshToken))
            {
                await _authApi.RevokeToken(user.RefreshToken, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Could not revoke Strava grant for user {UserId}; continuing local deletion, residual webhook events will be ignored.",
                LogInput.Sanitize(user.Id));
        }

        jobs.EnqueueAccountDelete(new AccountDeleteJob { UserId = user.Id });

        context.Response.Cookies.Delete("session", new CookieOptions
        {
            Secure = true,
            HttpOnly = false,
            SameSite = SameSiteMode.None,
            Path = "/",
        });
        return TypedResults.NoContent();
    }
}
