using System.Net;

namespace Stigar.Core.Services.StravaClient;

public sealed class StravaTokenExchangeException : InvalidOperationException
{
    public StravaTokenExchangeException(HttpStatusCode statusCode, string? error, string? errorDescription)
        : base($"Strava token exchange failed with {(int)statusCode} ({statusCode}).")
    {
        StatusCode = statusCode;
        Error = error;
        ErrorDescription = errorDescription;
    }

    public HttpStatusCode StatusCode { get; }
    public string? Error { get; }
    public string? ErrorDescription { get; }
}
