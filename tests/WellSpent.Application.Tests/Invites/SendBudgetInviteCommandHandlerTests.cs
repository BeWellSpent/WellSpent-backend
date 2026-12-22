using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Common;
using WellSpent.Application.Configuration;
using WellSpent.Application.Invites;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Invites;

public sealed class SendBudgetInviteCommandHandlerTests
{
    private readonly IInviteRepository _invites = Substitute.For<IInviteRepository>();
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IEmailSender _emailSender = Substitute.For<IEmailSender>();

    private InviteService CreateHandler() => new(_invites, _profiles, _users, NullLogger<InviteService>.Instance, new BudgetAccessGuard(_profiles), _emailSender, Options.Create(new AuthOptions { FrontendUrl = "http://localhost:3000" }));

    private (Guid AdminId, Guid ProfileId) SetUpAdminOwner()
    {
        var profileId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = adminId, Name = "Shared Budget" });
        SetUpCaller(adminId, verified: true);
        return (adminId, profileId);
    }

    private void SetUpCaller(Guid id, bool verified, string accountType = "standard") =>
        _users.GetByIdAsync(id, Arg.Any<CancellationToken>())
            .Returns(new User { Id = id, Email = "admin@example.com", IsVerified = verified, AccountType = accountType });

    [Theory]
    [InlineData("admin")]
    [InlineData("unspecified")]
    [InlineData("")]
    public async Task DisallowedRole_Throws(string role)
    {
        var (adminId, profileId) = SetUpAdminOwner();

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().SendBudgetInvite(adminId, profileId, "x@example.com", role, null, CancellationToken.None));
    }

    [Fact]
    public async Task NonAdmin_ThrowsForbidden()
    {
        var profileId = Guid.NewGuid();
        var viewerId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = Guid.NewGuid(), Name = "Budget" });
        _profiles.GetPersonByUserIdAsync(profileId, viewerId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 1, BudgetProfileId = profileId, UserId = viewerId, Role = "viewer" });

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateHandler().SendBudgetInvite(viewerId, profileId, "x@example.com", "collaborator", null, CancellationToken.None));
    }

    [Fact]
    public async Task Success_CreatesInvite_NormalizesEmail_SendsEmail_EmptyNamesInResponse()
    {
        var (adminId, profileId) = SetUpAdminOwner();
        _invites.CreateAsync(Arg.Any<BudgetInvite>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<BudgetInvite>());

        var result = await CreateHandler().SendBudgetInvite(adminId, profileId, "  New@Example.com  ", "viewer", null, CancellationToken.None);

        Assert.Equal("new@example.com", result.Email);
        // Mirrors Go's toProtoInvite(inv, "", "") exactly for this RPC.
        Assert.Equal("", result.BudgetName);
        Assert.Equal("", result.InviterName);
        await _emailSender.Received(1).SendAsync("new@example.com", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkedPersonNotInBudget_Throws()
    {
        var (adminId, profileId) = SetUpAdminOwner();
        _profiles.GetPersonAsync(42, profileId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPerson>(new NotFoundException("budget_person", "42")));

        await Assert.ThrowsAsync<NotFoundException>(() => CreateHandler().SendBudgetInvite(adminId, profileId, "x@example.com", "viewer", 42, CancellationToken.None));
    }

    [Fact]
    public async Task EmailSendFailure_DoesNotFailTheInvite()
    {
        var (adminId, profileId) = SetUpAdminOwner();
        _invites.CreateAsync(Arg.Any<BudgetInvite>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<BudgetInvite>());
        _emailSender.SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("resend down")));

        var result = await CreateHandler().SendBudgetInvite(adminId, profileId, "x@example.com", "viewer", null, CancellationToken.None);

        Assert.Equal("x@example.com", result.Email);
    }

    [Fact]
    public async Task BudgetNameWithMarkup_IsEncodedInBody_AndAbsentFromSubject()
    {
        var profileId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = adminId, Name = "<a href=\"https://evil.example\">Verify</a>" });
        SetUpCaller(adminId, verified: true);
        _invites.CreateAsync(Arg.Any<BudgetInvite>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetInvite>());

        await CreateHandler().SendBudgetInvite(adminId, profileId, "x@example.com", "viewer", null, CancellationToken.None);

        var call = _emailSender.ReceivedCalls().Single();
        var (subject, html) = ((string)call.GetArguments()[1]!, (string)call.GetArguments()[2]!);
        Assert.DoesNotContain("<a href=\"https://evil.example\"", html);
        Assert.Contains("&lt;a href=&quot;https://evil.example&quot;&gt;Verify&lt;/a&gt;", html);
        Assert.DoesNotContain("evil", subject);
    }

    [Fact]
    public async Task UnverifiedCaller_ThrowsForbidden_AndSendsNothing()
    {
        var (adminId, profileId) = SetUpAdminOwner();
        SetUpCaller(adminId, verified: false);

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateHandler().SendBudgetInvite(adminId, profileId, "x@example.com", "viewer", null, CancellationToken.None));

        await _invites.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
        await _emailSender.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task TestAccount_CountsAsVerified()
    {
        var (adminId, profileId) = SetUpAdminOwner();
        SetUpCaller(adminId, verified: false, accountType: "test");
        _invites.CreateAsync(Arg.Any<BudgetInvite>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetInvite>());

        var result = await CreateHandler().SendBudgetInvite(adminId, profileId, "x@example.com", "viewer", null, CancellationToken.None);

        Assert.Equal("x@example.com", result.Email);
    }

    [Theory]
    [InlineData("not-an-email")]
    [InlineData("")]
    public async Task InvalidEmail_ThrowsValidation(string email)
    {
        var (adminId, profileId) = SetUpAdminOwner();

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().SendBudgetInvite(adminId, profileId, email, "viewer", null, CancellationToken.None));
    }

    [Theory]
    [InlineData(InviteDisplay.MaxInvitesPerUserPerDay, 0)]
    [InlineData(0, InviteDisplay.MaxInvitesPerBudgetPerDay)]
    public async Task OverDailyCap_ThrowsTooManyRequests_AndSendsNothing(int byUser, int byBudget)
    {
        var (adminId, profileId) = SetUpAdminOwner();
        _invites.CountByInviterSinceAsync(adminId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(byUser);
        _invites.CountByProfileSinceAsync(profileId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(byBudget);

        await Assert.ThrowsAsync<TooManyRequestsException>(() => CreateHandler().SendBudgetInvite(adminId, profileId, "x@example.com", "viewer", null, CancellationToken.None));

        await _invites.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
        await _emailSender.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task JustUnderTheCaps_StillSends()
    {
        var (adminId, profileId) = SetUpAdminOwner();
        _invites.CountByInviterSinceAsync(adminId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(InviteDisplay.MaxInvitesPerUserPerDay - 1);
        _invites.CountByProfileSinceAsync(profileId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(InviteDisplay.MaxInvitesPerBudgetPerDay - 1);
        _invites.CreateAsync(Arg.Any<BudgetInvite>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<BudgetInvite>());

        await CreateHandler().SendBudgetInvite(adminId, profileId, "x@example.com", "viewer", null, CancellationToken.None);

        await _emailSender.Received(1).SendAsync("x@example.com", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkedPersonAlreadyHasAnAccount_Throws_AndNothingIsCreated()
    {
        var (adminId, profileId) = SetUpAdminOwner();
        _profiles.GetPersonAsync(42, profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 42, BudgetProfileId = profileId, UserId = Guid.NewGuid(), Role = "viewer" });

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().SendBudgetInvite(adminId, profileId, "x@example.com", "viewer", 42, CancellationToken.None));

        await _invites.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
    }
}
