using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Auth;
using Xunit;

namespace WellSpent.Application.Tests.Auth;

public sealed class GetGoogleAuthUrlQueryHandlerTests
{
    [Fact]
    public async Task Handle_ReturnsUrlFromClient()
    {
        var google = Substitute.For<IGoogleOAuthClient>();
        google.GetAuthUrl("csrf-state", Arg.Any<string?>()).Returns("https://accounts.google.com/...&state=csrf-state");

        var result = await new AuthService(null!, null!, null!, null!, null!, null!, null!, google, null!, null!, null!, null!, null!, null!).GetGoogleAuthUrl("csrf-state", null, CancellationToken.None);

        Assert.Equal("https://accounts.google.com/...&state=csrf-state", result);
    }
}
