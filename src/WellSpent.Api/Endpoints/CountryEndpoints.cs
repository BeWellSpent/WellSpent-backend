using WellSpent.Application.Countries;

namespace WellSpent.Api.Endpoints;

public static class CountryEndpoints
{
    public static void MapCountryEndpoints(this IEndpointRouteBuilder app)
    {
        // Public, global, rarely-changing — three rows that change roughly
        // never. Same path/shape as the existing Go REST endpoint.
        app.MapGet("/rest/v1/countries", async (CountryService countryService, CancellationToken ct) =>
        {
            var countries = await countryService.ListCountries(ct);
            return Results.Ok(new { countries });
        }).WithTags("reference");
    }
}
