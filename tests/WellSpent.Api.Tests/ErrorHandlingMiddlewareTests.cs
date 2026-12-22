using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using WellSpent.Api.Errors;
using Xunit;

namespace WellSpent.Api.Tests;

public sealed class ErrorHandlingMiddlewareTests
{
    private static async Task<int> Run(Exception ex, bool clientAborted)
    {
        var aborted = new CancellationTokenSource();
        if (clientAborted)
        {
            aborted.Cancel();
        }
        var context = new DefaultHttpContext { RequestAborted = aborted.Token };
        context.Response.Body = new MemoryStream();
        await new ErrorHandlingMiddleware(_ => throw ex, NullLogger<ErrorHandlingMiddleware>.Instance).InvokeAsync(context);
        return context.Response.StatusCode;
    }

    [Fact]
    public async Task ErrorBody_UsesTheContractsCamelCaseNames()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await new ErrorHandlingMiddleware(_ => throw new WellSpent.Domain.Exceptions.ForbiddenException("nope"), NullLogger<ErrorHandlingMiddleware>.Instance).InvokeAsync(context);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Equal("""{"code":"forbidden","message":"nope"}""", body);
    }

    [Fact]
    public async Task CancelledByClient_Is499_NotA500() =>
        Assert.Equal(499, await Run(new TaskCanceledException(), clientAborted: true));

    [Fact]
    public async Task CancellationWithoutClientAbort_StillA500() =>
        Assert.Equal(500, await Run(new TaskCanceledException(), clientAborted: false));

    private static async Task<string> Body(Exception ex)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await new ErrorHandlingMiddleware(_ => throw ex, NullLogger<ErrorHandlingMiddleware>.Instance).InvokeAsync(context);
        context.Response.Body.Position = 0;
        return await new StreamReader(context.Response.Body).ReadToEndAsync();
    }

    [Fact]
    public async Task UnmappedException_ReturnsAFixedMessage_NeverItsOwn()
    {
        var body = await Body(new InvalidOperationException("23505: duplicate key value violates unique constraint \"users_email_key\""));

        Assert.Equal("""{"code":"internal","message":"internal server error"}""", body);
        Assert.DoesNotContain("users_email_key", body);
    }

    [Theory]
    [InlineData(typeof(WellSpent.Domain.Exceptions.NotFoundException), "not_found")]
    [InlineData(typeof(WellSpent.Domain.Exceptions.AppValidationException), "invalid_argument")]
    public async Task MappedExceptions_KeepTheirOwnMessage(Type type, string code)
    {
        var ex = type == typeof(WellSpent.Domain.Exceptions.NotFoundException)
            ? (Exception)new WellSpent.Domain.Exceptions.NotFoundException("thing", "42")
            : new WellSpent.Domain.Exceptions.AppValidationException("role must be viewer");

        var body = await Body(ex);

        using var json = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
        Assert.Equal(ex.Message, json.RootElement.GetProperty("message").GetString());
    }
}
