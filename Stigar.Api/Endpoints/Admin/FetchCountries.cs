using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Stigar.Api.Http;
using Stigar.Core.Services.Postgres.Spatial.Ingestion;

namespace Stigar.Api.Endpoints.Admin;

public class FetchCountries(
    IOsmFeatureIngestionService ingestionService,
    IConfiguration configuration,
    ILogger<FetchCountries> logger)
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) =>
        app.MapPost("/api/manage/countries/fetch",
            (HttpContext context, [FromServices] FetchCountries endpoint) => endpoint.Handle(context, context.RequestAborted));

    public async Task<IResult> Handle(HttpContext context, CancellationToken cancellationToken)
    {
        if (!context.IsAdminAuthorized(configuration))
            return TypedResults.Unauthorized();

        var osmIdsParam = context.Request.Query["osmIds"].ToString();
        var codesParam = context.Request.Query["countryCodes"].ToString();

        IReadOnlyList<string>? countryCodes = null;
        IReadOnlyList<(string osmType, long osmId)>? osmIds = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(osmIdsParam))
            {
                osmIds = osmIdsParam
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(id =>
                    {
                        var parts = id.Split(':', 2);
                        if (parts.Length != 2 || !long.TryParse(parts[1], out var osmId))
                            throw new FormatException($"Invalid osm id '{id}'. Expected '<type>:<id>', e.g. 'relation:14296'.");
                        return (osmType: parts[0], osmId);
                    })
                    .Distinct()
                    .ToList();
            }
            else if (!string.IsNullOrWhiteSpace(codesParam))
            {
                countryCodes = codesParam
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(c => c.ToUpperInvariant())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            var ingestion = await ingestionService.EnsureCountriesAsync(countryCodes, osmIds, cancellationToken);

            if (ingestion.Failed > 0)
            {
                logger.LogWarning(
                    "{Failed} of {Discovered} discovered country relation(s) failed to fetch or store",
                    ingestion.Failed,
                    ingestion.Discovered);
            }

            return TypedResults.Ok(new CountryFetchResult(
                Requested: ingestion.Requested,
                Discovered: ingestion.Discovered,
                AlreadyStored: ingestion.AlreadyStored,
                FeaturesUpserted: ingestion.FeaturesUpserted,
                Failed: ingestion.Failed));
        }
        catch (FormatException ex)
        {
            return TypedResults.BadRequest(ex.Message);
        }
    }
}

/// <summary>Outcome of an admin_level=2 country discovery/fetch.</summary>
public record CountryFetchResult(
    int Requested,
    int Discovered,
    int AlreadyStored,
    int FeaturesUpserted,
    int Failed);
