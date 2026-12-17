using Stigar.Core.Models;
using Microsoft.Extensions.Logging;
using Stigar.Core.Services.Postgres;
using Stigar.Core.Services.StravaClient;
using Stigar.Core.Services.StravaClient.Model;

namespace Stigar.Core.Services;

public class StravaTokenService(
    ILogger<StravaTokenService> _logger,
    AuthenticationApi _authApi,
    IUserRepository _usersRepository)
{
    public async Task<string?> GetValidAccessToken(Models.User user)
    {
        if (user.RefreshToken == null)
            return null;

        if (user.AccessToken != null && user.TokenExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            return user.AccessToken;

        TokenResponse tokenResponse;
        try
        {
            tokenResponse = await _authApi.RefreshToken(user.RefreshToken);
        }
        catch (StravaTokenExchangeException ex)
        {
            _logger.LogWarning(
                "Strava token refresh failed for user {UserId}: status={StatusCode}, error={Error}, description={Description}",
                user.Id,
                (int)ex.StatusCode,
                ex.Error,
                ex.ErrorDescription);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unexpected Strava token refresh failure for user {UserId}", user.Id);
            return null;
        }

        user.RefreshToken = tokenResponse.RefreshToken;
        user.AccessToken = tokenResponse.AccessToken;
        user.TokenExpiresAt = tokenResponse.ExpiresAt;
        if (!string.IsNullOrWhiteSpace(tokenResponse.Scope))
            user.StravaScope = tokenResponse.Scope;

        await _usersRepository.Upsert(user);

        return tokenResponse.AccessToken;
    }
}
