using WellSpent.Api.Auth;
using WellSpent.Application.Changelog;
using WellSpent.Api.Json;

namespace WellSpent.Api.Endpoints;

public static class ChangelogEndpoints
{
    public static void MapChangelogEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/changelog").WithTags("changelog").RequireAuthorization();

        // Authenticated but not superuser-gated — the reader-facing call
        // behind the "what's new" prompt and the Help browser. Same
        // path/shape as the existing Go REST endpoint.
        group.MapGet("", async (string[]? component, int? limitPerComponent, ChangelogService changelogService, CancellationToken ct) =>
        {
            var result = await changelogService.ListChangelog(component ?? [], limitPerComponent ?? 0, ct);
            return Results.Ok(new ReleasesCurrentServerVersionResponse(result.Releases, result.CurrentServerVersion));
        });

        // Superuser-only, enforced in the handler. No admin UI — releases are
        // normally published via scripts/changelog.sh; this is the
        // equivalent direct call for the new backend.
        group.MapPost("/releases", async (CreateReleaseRequestBody body, HttpContext ctx, ChangelogService changelogService, CancellationToken ct) =>
        {
            var items = body.Items.Select(i => new CreateChangelogItemInput(i.ChangeType, i.Summary)).ToList();
            var release = await changelogService.CreateChangelogRelease(CurrentUser.GetId(ctx), body.Component, body.Version, body.ReleasedAt, items, ct);
            return Results.Ok(new ReleaseResponse(release));
        });
    }

    internal sealed record CreateReleaseItemBody(string ChangeType, Dictionary<string, string> Summary);

    internal sealed record CreateReleaseRequestBody(
        string Component, string Version, DateTime? ReleasedAt, List<CreateReleaseItemBody> Items);
}
