using WellSpent.Application.Common;
using Xunit;

namespace WellSpent.Application.Tests.Common;

public sealed class LogMaskTests
{
    [Theory]
    [InlineData("jane@example.com", "j***@example.com")]
    [InlineData("a@b.co", "a***@b.co")]
    [InlineData("no-at-sign", "***")]
    [InlineData("@leading", "***")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Email_KeepsOnlyTheFirstLetterAndDomain(string? input, string expected) =>
        Assert.Equal(expected, LogMask.Email(input));

    [Theory]
    [InlineData("0123456789abcdef", "...abcdef")]
    [InlineData("short", "***")]
    [InlineData(null, "")]
    public void Token_KeepsOnlyTheTail(string? input, string expected) =>
        Assert.Equal(expected, LogMask.Token(input));

    [Theory]
    [InlineData("/rest/v1/invite-tokens/3f2b8c1e-aaaa-bbbb-cccc-0123456789ab", "/rest/v1/invite-tokens/...6789ab")]
    [InlineData("/rest/v1/invite-tokens/3f2b8c1e-aaaa-bbbb-cccc-0123456789ab/accept", "/rest/v1/invite-tokens/...6789ab/accept")]
    [InlineData("/rest/v1/users/me", "/rest/v1/users/me")]
    public void RequestPath_MasksOnlyTheInviteToken(string path, string expected) =>
        Assert.Equal(expected, LogMask.RequestPath(path));
}
