using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Auth;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using Xunit;

namespace WellSpent.Application.Tests.Auth;

public sealed class LogoutCommandHandlerTests
{
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();

    private AuthService CreateHandler() => new(null!, null!, null!, null!, _refreshTokens, null!, NullLogger<AuthService>.Instance, null!, null!, null!, null!, null!, null!, null!);

    [Fact]
    public async Task KnownToken_RevokesIt()
    {
        var row = new WellSpent.Domain.Entities.RefreshToken
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), DeviceId = "device-1", TokenHash = "irrelevant", ExpiresAt = DateTime.UtcNow.AddDays(1),
        };
        _refreshTokens.GetByHashAsync(RefreshTokenGenerator.Hash("raw-token"), Arg.Any<CancellationToken>()).Returns(row);

        await CreateHandler().Logout("raw-token", CancellationToken.None);

        await _refreshTokens.Received(1).RevokeAsync(row.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownToken_StillSucceeds()
    {
        _refreshTokens.GetByHashAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((WellSpent.Domain.Entities.RefreshToken?)null);

        await CreateHandler().Logout("unknown-token", CancellationToken.None);

        await _refreshTokens.DidNotReceive().RevokeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }
}
