using WellSpent.Api.Auth;
using WellSpent.Application.Categories;
using WellSpent.Api.Json;

namespace WellSpent.Api.Endpoints;

public static class CategoryEndpoints
{
    public static void MapCategoryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/rest/v1/categories").WithTags("categories").RequireAuthorization();

        group.MapGet("", async (Guid? budgetProfileId, HttpContext ctx, CategoryService categoryService, CancellationToken ct) =>
        {
            var categories = await categoryService.ListCategories(CurrentUser.GetId(ctx), budgetProfileId, ct);
            return Results.Ok(new CategoriesResponse(categories));
        });

        group.MapPost("", async (CategoryRequestBody body, HttpContext ctx, CategoryService categoryService, CancellationToken ct) =>
        {
            var category = await categoryService.CreateCategory(CurrentUser.GetId(ctx), body.Name, body.Color, ct);
            return Results.Ok(new CategoryResponse(category));
        });

        group.MapPut("/{id:int}", async (int id, CategoryRequestBody body, HttpContext ctx, CategoryService categoryService, CancellationToken ct) =>
        {
            var category = await categoryService.UpdateCategory(CurrentUser.GetId(ctx), id, body.Name, body.Color, ct);
            return Results.Ok(new CategoryResponse(category));
        });

        group.MapDelete("/{id:int}", async (int id, int replacementId, HttpContext ctx, CategoryService categoryService, CancellationToken ct) =>
        {
            await categoryService.DeleteCategory(CurrentUser.GetId(ctx), id, replacementId, ct);
            return Results.Ok();
        });
    }

    internal sealed record CategoryRequestBody(string Name, string Color);
}
