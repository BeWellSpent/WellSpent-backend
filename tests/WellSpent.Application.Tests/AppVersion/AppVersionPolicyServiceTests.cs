using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using WellSpent.Application.AppVersion;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.AppVersion;

public sealed class AppVersionPolicyServiceTests
{
    private readonly IAppVersionPolicyRepository _repo = Substitute.For<IAppVersionPolicyRepository>();

    private AppVersionPolicyService Service(string minimum = "", string url = "") =>
        new(_repo, new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new AppVersionOptions { IosMinimumBuild = minimum, IosUpdateUrl = url }),
            NullLogger<AppVersionPolicyService>.Instance);

    private static Task<AppVersionPolicyDto?> Get(AppVersionPolicyService s, string platform = "ios") =>
        s.GetPolicyAsync(platform, CancellationToken.None);

    private static AppVersionPolicy Row(int build, string url = "https://testflight.apple.com/join/abc") =>
        new() { Platform = "ios", MinimumBuild = build, UpdateUrl = url };

    [Fact]
    public async Task NothingConfigured_EnforcesNothing()
    {
        Assert.Null(await Get(Service("", ""), "ios"));
    }

    [Fact]
    public async Task ValidConfig_ReturnsThePolicy()
    {
        var policy = await Get(Service("154", "https://testflight.apple.com/join/abc"));

        Assert.Equal(new AppVersionPolicyDto("ios", 154, "https://testflight.apple.com/join/abc"), policy);
    }

    [Theory]
    [InlineData("itms-beta://testflight.apple.com/join/abc")]
    [InlineData("itms-apps://itunes.apple.com/app/id123")]
    public async Task StoreSchemesAreAllowed(string url)
    {
        Assert.NotNull(await Get(Service("10", url), "ios"));
    }

    [Theory]
    [InlineData("154", "")]
    [InlineData("", "https://example.com")]
    public async Task HalfAPolicyIsIgnored_SoNobodyIsBlockedWithNowhereToGo(string minimum, string url)
    {
        Assert.Null(await Get(Service(minimum, url), "ios"));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("1.5")]
    public async Task AnInvalidMinimumIsIgnored(string minimum)
    {
        Assert.Null(await Get(Service(minimum, "https://example.com"), "ios"));
    }

    [Theory]
    [InlineData("http://example.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("not a url")]
    public async Task AnUnsafeOrMalformedUrlIsIgnored(string url)
    {
        Assert.Null(await Get(Service("154", url), "ios"));
    }

    [Fact]
    public async Task PlatformIsCaseInsensitive()
    {
        Assert.NotNull(await Get(Service("154", "https://example.com"), " IOS "));
    }

    [Fact]
    public async Task AndroidHasNoPolicyYet()
    {
        Assert.Null(await Get(Service("154", "https://example.com"), "android"));
    }

    [Fact]
    public async Task UnknownPlatform_IsAValidationError()
    {
        await Assert.ThrowsAsync<AppValidationException>(() => Get(Service("154", "https://example.com"), "windows"));
    }

    [Fact]
    public async Task ARowWins_OverTheEnvVars()
    {
        _repo.FindAsync("ios", Arg.Any<CancellationToken>()).Returns(Row(157));

        var policy = await Get(Service("154", "https://example.com/env"));

        Assert.Equal(new AppVersionPolicyDto("ios", 157, "https://testflight.apple.com/join/abc"), policy);
    }

    [Fact]
    public async Task NoRow_FallsBackToTheEnvVars()
    {
        _repo.FindAsync("ios", Arg.Any<CancellationToken>()).Returns((AppVersionPolicy?)null);

        Assert.Equal(154, (await Get(Service("154", "https://example.com")))!.MinimumBuild);
    }

    [Fact]
    public async Task AMalformedRow_IsIgnored_SoNobodyIsBlocked()
    {
        _repo.FindAsync("ios", Arg.Any<CancellationToken>()).Returns(Row(157, "http://insecure.example.com"));

        Assert.Null(await Get(Service()));
    }

    [Fact]
    public async Task ADatabaseError_FailsOpenOnTheEnvVars()
    {
        _repo.FindAsync("ios", Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("db down"));

        Assert.Equal(154, (await Get(Service("154", "https://example.com")))!.MinimumBuild);
    }

    [Fact]
    public async Task TheRowIsCached_SoALaunchDoesNotHitTheDatabaseEveryTime()
    {
        _repo.FindAsync("ios", Arg.Any<CancellationToken>()).Returns(Row(157));
        var service = Service();

        await Get(service);
        await Get(service);

        await _repo.Received(1).FindAsync("ios", Arg.Any<CancellationToken>());
    }
}
