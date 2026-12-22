using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Invites;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Invites;

public sealed class AcceptBudgetInviteCommandHandlerTests
{
    private readonly IInviteRepository _invites = Substitute.For<IInviteRepository>();
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private InviteService CreateHandler() =>
        new(_invites, _profiles, _users, NullLogger<InviteService>.Instance, null!, null!, null!);

    private BudgetInvite PendingInvite(Guid token, Guid profileId, long? budgetPersonId = null) => new()
    {
        Id = Guid.NewGuid(), Token = token, BudgetProfileId = profileId, Email = "a@example.com",
        Role = "collaborator", Status = "pending", InvitedBy = Guid.NewGuid(),
        ExpiresAt = DateTime.UtcNow.AddDays(1), BudgetPersonId = budgetPersonId,
    };

    [Fact]
    public async Task ExpiredInvite_Propagates()
    {
        var token = Guid.NewGuid();
        var invite = PendingInvite(token, Guid.NewGuid());
        invite.ExpiresAt = DateTime.UtcNow.AddDays(-1);
        _invites.GetByTokenAsync(token, Arg.Any<CancellationToken>()).Returns(invite);

        await Assert.ThrowsAsync<AppValidationException>(
            () => CreateHandler().AcceptBudgetInvite(Guid.NewGuid(), token, CancellationToken.None));
    }

    [Fact]
    public async Task AlreadyAMember_IsIdempotent_MarksAcceptedAndReturnsProfileId()
    {
        var token = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        var invite = PendingInvite(token, profileId);
        _invites.GetByTokenAsync(token, Arg.Any<CancellationToken>()).Returns(invite);
        _users.GetByIdAsync(callerId, Arg.Any<CancellationToken>()).Returns(new User { Id = callerId, Email = "a@example.com", IsVerified = true });
        _profiles.ExistsPersonForUserAsync(profileId, callerId, Arg.Any<CancellationToken>()).Returns(true);

        var result = await CreateHandler().AcceptBudgetInvite(callerId, token, CancellationToken.None);

        Assert.Equal(profileId, result);
        await _profiles.DidNotReceive().AddPersonAsync(Arg.Any<BudgetPerson>(), Arg.Any<CancellationToken>());
        await _profiles.DidNotReceive().LinkPersonToUserAsync(Arg.Any<int>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _invites.Received(1).UpdateStatusAsync(invite.Id, "accepted", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkedToExistingPlaceholder_LinksRatherThanCreates()
    {
        var token = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        var invite = PendingInvite(token, profileId, budgetPersonId: 7);
        _invites.GetByTokenAsync(token, Arg.Any<CancellationToken>()).Returns(invite);
        _users.GetByIdAsync(callerId, Arg.Any<CancellationToken>()).Returns(new User { Id = callerId, Email = "a@example.com", IsVerified = true });
        _profiles.ExistsPersonForUserAsync(profileId, callerId, Arg.Any<CancellationToken>()).Returns(false);
        _profiles.GetPersonAsync(7, profileId, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = 7, BudgetProfileId = profileId, Role = "unspecified" });

        var result = await CreateHandler().AcceptBudgetInvite(callerId, token, CancellationToken.None);

        Assert.Equal(profileId, result);
        await _profiles.Received(1).LinkPersonToUserAsync(7, callerId, "collaborator", Arg.Any<CancellationToken>());
        await _profiles.DidNotReceive().AddPersonAsync(Arg.Any<BudgetPerson>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoLinkedPerson_CreatesNewBudgetPerson()
    {
        var token = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        var invite = PendingInvite(token, profileId);
        _invites.GetByTokenAsync(token, Arg.Any<CancellationToken>()).Returns(invite);
        _users.GetByIdAsync(callerId, Arg.Any<CancellationToken>())
            .Returns(new User { Id = callerId, Email = "a@example.com", IsVerified = true, FirstName = "Ada", LastName = "Lovelace" });
        _profiles.ExistsPersonForUserAsync(profileId, callerId, Arg.Any<CancellationToken>()).Returns(false);

        await CreateHandler().AcceptBudgetInvite(callerId, token, CancellationToken.None);

        await _profiles.Received(1).AddPersonAsync(
            Arg.Is<BudgetPerson>(p => p.BudgetProfileId == profileId && p.UserId == callerId && p.UserName == "Ada Lovelace" && p.Role == "collaborator"),
            Arg.Any<CancellationToken>());
        await _invites.Received(1).UpdateStatusAsync(invite.Id, "accepted", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MarkAcceptedFailure_IsSwallowed_StillReturnsProfileId()
    {
        var token = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        var invite = PendingInvite(token, profileId);
        _invites.GetByTokenAsync(token, Arg.Any<CancellationToken>()).Returns(invite);
        _users.GetByIdAsync(callerId, Arg.Any<CancellationToken>()).Returns(new User { Id = callerId, Email = "a@example.com", IsVerified = true });
        _profiles.ExistsPersonForUserAsync(profileId, callerId, Arg.Any<CancellationToken>()).Returns(true);
        _invites.UpdateStatusAsync(invite.Id, "accepted", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetInvite>(new InvalidOperationException("db hiccup")));

        var result = await CreateHandler().AcceptBudgetInvite(callerId, token, CancellationToken.None);

        Assert.Equal(profileId, result);
    }

    private (Guid Token, Guid ProfileId, Guid CallerId, BudgetInvite Invite) SetUpInvite(User caller, long? budgetPersonId = null)
    {
        var token = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        var invite = PendingInvite(token, profileId, budgetPersonId);
        _invites.GetByTokenAsync(token, Arg.Any<CancellationToken>()).Returns(invite);
        _users.GetByIdAsync(caller.Id, Arg.Any<CancellationToken>()).Returns(caller);
        return (token, profileId, caller.Id, invite);
    }

    [Fact]
    public async Task CallerWithAnotherEmail_IsForbidden_AndNothingIsLinked()
    {
        var (token, _, callerId, invite) = SetUpInvite(new User { Id = Guid.NewGuid(), Email = "someone-else@example.com", IsVerified = true });

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateHandler().AcceptBudgetInvite(callerId, token, CancellationToken.None));

        await _profiles.DidNotReceive().AddPersonAsync(Arg.Any<BudgetPerson>(), Arg.Any<CancellationToken>());
        await _profiles.DidNotReceive().LinkPersonToUserAsync(Arg.Any<int>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _invites.DidNotReceive().UpdateStatusAsync(invite.Id, "accepted", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MatchingEmailButUnverifiedCaller_IsForbidden()
    {
        var (token, _, callerId, _) = SetUpInvite(new User { Id = Guid.NewGuid(), Email = "a@example.com", IsVerified = false });

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateHandler().AcceptBudgetInvite(callerId, token, CancellationToken.None));

        await _profiles.DidNotReceive().AddPersonAsync(Arg.Any<BudgetPerson>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AppleRelayAddress_CannotRedeemAnInviteSentElsewhere()
    {
        var (token, _, callerId, _) = SetUpInvite(new User { Id = Guid.NewGuid(), Email = "abc123@privaterelay.appleid.com", IsVerified = true });

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateHandler().AcceptBudgetInvite(callerId, token, CancellationToken.None));
    }

    [Fact]
    public async Task EmailMatch_IgnoresCaseAndSurroundingSpace()
    {
        var (token, profileId, callerId, _) = SetUpInvite(new User { Id = Guid.NewGuid(), Email = " A@Example.com ", IsVerified = true });
        _profiles.ExistsPersonForUserAsync(profileId, callerId, Arg.Any<CancellationToken>()).Returns(true);

        var result = await CreateHandler().AcceptBudgetInvite(callerId, token, CancellationToken.None);

        Assert.Equal(profileId, result);
    }

    [Fact]
    public async Task TestAccount_CountsAsVerified()
    {
        var (token, profileId, callerId, _) = SetUpInvite(new User { Id = Guid.NewGuid(), Email = "a@example.com", IsVerified = false, AccountType = "test" });
        _profiles.ExistsPersonForUserAsync(profileId, callerId, Arg.Any<CancellationToken>()).Returns(true);

        Assert.Equal(profileId, await CreateHandler().AcceptBudgetInvite(callerId, token, CancellationToken.None));
    }

    [Fact]
    public async Task InviteAimedAtAnAlreadyLinkedPerson_IsRefused_AndNeverOverwritesIt()
    {
        var (token, profileId, callerId, _) = SetUpInvite(new User { Id = Guid.NewGuid(), Email = "a@example.com", IsVerified = true }, budgetPersonId: 7);
        _profiles.ExistsPersonForUserAsync(profileId, callerId, Arg.Any<CancellationToken>()).Returns(false);
        _profiles.GetPersonAsync(7, profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 7, BudgetProfileId = profileId, UserId = Guid.NewGuid(), Role = "admin" });

        await Assert.ThrowsAsync<AppValidationException>(() => CreateHandler().AcceptBudgetInvite(callerId, token, CancellationToken.None));

        await _profiles.DidNotReceive().LinkPersonToUserAsync(Arg.Any<int>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
