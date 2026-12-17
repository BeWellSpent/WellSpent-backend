using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WellSpent.Application.AppVersion;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.AppVersion;

public sealed class AppVersionPolicyServiceTests
{
    private static AppVersionPolicyService Service(string minimum, string url) =>
        new(Options.Create(new AppVersionOptions { IosMinimumBuild = minimum, IosUpdateUrl = url }), NullLogger<AppVersionPolicyService>.Instance);

    [Fact]
    public void NothingConfigured_EnforcesNothing()
    {
        Assert.Null(Service("", "").GetPolicy("ios"));
    }

    [Fact]
    public void ValidConfig_ReturnsThePolicy()
    {
        var policy = Service("154", "https://testflight.apple.com/join/abc").GetPolicy("ios");

        Assert.Equal(new AppVersionPolicyDto("ios", 154, "https://testflight.apple.com/join/abc"), policy);
    }

    [Theory]
    [InlineData("itms-beta://testflight.apple.com/join/abc")]
    [InlineData("itms-apps://itunes.apple.com/app/id123")]
    public void StoreSchemesAreAllowed(string url)
    {
        Assert.NotNull(Service("10", url).GetPolicy("ios"));
    }

    [Theory]
    [InlineData("154", "")]
    [InlineData("", "https://example.com")]
    public void HalfAPolicyIsIgnored_SoNobodyIsBlockedWithNowhereToGo(string minimum, string url)
    {
        Assert.Null(Service(minimum, url).GetPolicy("ios"));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("1.5")]
    public void AnInvalidMinimumIsIgnored(string minimum)
    {
        Assert.Null(Service(minimum, "https://example.com").GetPolicy("ios"));
    }

    [Theory]
    [InlineData("http://example.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("not a url")]
    public void AnUnsafeOrMalformedUrlIsIgnored(string url)
    {
        Assert.Null(Service("154", url).GetPolicy("ios"));
    }

    [Fact]
    public void PlatformIsCaseInsensitive()
    {
        Assert.NotNull(Service("154", "https://example.com").GetPolicy(" IOS "));
    }

    [Fact]
    public void AndroidHasNoPolicyYet()
    {
        Assert.Null(Service("154", "https://example.com").GetPolicy("android"));
    }

    [Fact]
    public void UnknownPlatform_IsAValidationError()
    {
        Assert.Throws<AppValidationException>(() => Service("154", "https://example.com").GetPolicy("windows"));
    }
}
