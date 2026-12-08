using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Configuration;
using WellSpent.Application.Notifications;
using WellSpent.Application.Plaid;
using WellSpent.Application.Plaid.Inactivity;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Tests.Plaid;

public sealed class InactivityRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 14, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset DaysAgo(double d) => Now.AddDays(-d);

    [Theory]
    [InlineData(29, 0, null, InactivityStep.None)]
    [InlineData(30, 0, null, InactivityStep.Notice1)]
    [InlineData(44, 1, 14.0, InactivityStep.None)]
    [InlineData(45, 1, 15.0, InactivityStep.Notice2)]
    [InlineData(55, 2, 10.0, InactivityStep.Notice3)]
    [InlineData(59, 3, 4.0, InactivityStep.None)]
    [InlineData(60, 3, 5.0, InactivityStep.Disconnect)]
    [InlineData(60, 0, null, InactivityStep.Notice1)]     // never warned: notices come first, never a straight disconnect
    [InlineData(120, 1, 2.0, InactivityStep.None)]         // long gone: still five days between notices
    [InlineData(120, 1, 5.0, InactivityStep.Notice2)]
    public void Steps_FollowTheTimeline(double idleDays, int stage, double? noticeDaysAgo, InactivityStep expected) =>
        Assert.Equal(expected, InactivityRules.Next(DaysAgo(idleDays), stage, noticeDaysAgo is { } n ? DaysAgo(n) : null, Now));

    [Fact]
    public void ActivityAfterANotice_ResetsIt() =>
        Assert.Equal(InactivityStep.Reset, InactivityRules.Next(DaysAgo(1), 2, DaysAgo(3), Now));

    [Fact]
    public void UnknownActivity_NeverActs() =>
        Assert.Equal(InactivityStep.None, InactivityRules.Next(null, 0, null, Now));
}

public sealed class InactivityRunTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 14, 0, 0, TimeSpan.Zero);
    private readonly IPlaidItemRepository _items = Substitute.For<IPlaidItemRepository>();
    private readonly IPlaidClient _plaid = Substitute.For<IPlaidClient>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();
    private readonly IEmailSender _email = Substitute.For<IEmailSender>();
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly INotificationRepository _notifications = Substitute.For<INotificationRepository>();

    private InactivityRun Run() => new(
        _items,
        new PlaidItemRemoval(_plaid, _crypto, Options.Create(new AuthOptions { EncryptionKey = "k" }), NullLogger<PlaidItemRemoval>.Instance),
        new NotificationDispatcher(_notifications, _profiles, _users, Substitute.For<IPushSender>(), Substitute.For<ITransactionRepository>(),
            Substitute.For<IExpenseAllocationRepository>(), _email, Options.Create(new AuthOptions()), NullLogger<NotificationDispatcher>.Instance),
        NullLogger<InactivityRun>.Instance);

    private InactivityCandidateRow Candidate(double idleDays, int stage = 0, double? noticeDaysAgo = null, bool verified = true)
    {
        var owner = new User { Id = Guid.NewGuid(), Email = "o@example.com", IsVerified = verified, LastActiveAt = Now.AddDays(-idleDays) };
        var item = new PlaidItem
        {
            Id = Guid.NewGuid(), UserId = owner.Id, BudgetProfileId = Guid.NewGuid(), AccessToken = "enc", ItemId = "i", InstitutionName = "Chase",
            InactivityNoticeStage = stage, InactivityNoticeAt = noticeDaysAgo is { } n ? Now.AddDays(-n) : null,
        };
        _profiles.ListPeopleAsync(item.BudgetProfileId, Arg.Any<CancellationToken>()).Returns([]);
        return new InactivityCandidateRow(item, owner);
    }

    [Fact]
    public async Task DryRun_ChangesAndSendsNothing()
    {
        List<InactivityCandidateRow> rows = [Candidate(30), Candidate(61, 3, 6)]; // built first: Candidate configures substitutes too
        _items.ListForInactivityCheckAsync(Arg.Any<CancellationToken>()).Returns(rows);

        var report = await Run().RunAsync(InactivityRun.DryRun, Now, CancellationToken.None);

        Assert.Equal((1, 1), (report.Notices, report.Disconnects));
        await _items.DidNotReceive().SetInactivityNoticeAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
        await _items.DidNotReceive().MarkDisconnectedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await _email.DidNotReceive().SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _plaid.DidNotReceive().RemoveItemAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Off_DoesNotEvenLook()
    {
        await Run().RunAsync(null, Now, CancellationToken.None);

        await _items.DidNotReceive().ListForInactivityCheckAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task On_SendsTheNoticeAndRecordsTheStage()
    {
        var c = Candidate(30);
        _items.ListForInactivityCheckAsync(Arg.Any<CancellationToken>()).Returns([c]);

        await Run().RunAsync(InactivityRun.On, Now, CancellationToken.None);

        await _email.Received(1).SendAsync("o@example.com", Arg.Is<string>(s => s.Contains("paused")), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _items.Received(1).SetInactivityNoticeAsync(c.Item.Id, 1, Now, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task On_DisconnectsAtPlaidFirst_ThenMarksItForInactivity()
    {
        var c = Candidate(61, 3, 6);
        _items.ListForInactivityCheckAsync(Arg.Any<CancellationToken>()).Returns([c]);
        _crypto.Decrypt("enc", "k").Returns("token");

        var report = await Run().RunAsync(InactivityRun.On, Now, CancellationToken.None);

        Assert.Equal(1, report.Disconnects);
        await _plaid.Received(1).RemoveItemAsync("token", Arg.Any<CancellationToken>());
        await _items.Received(1).MarkDisconnectedAsync(c.Item.Id, "inactivity", Now, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task On_PlaidRefusing_KeepsTheLinkLive_ForTomorrow()
    {
        var c = Candidate(61, 3, 6);
        _items.ListForInactivityCheckAsync(Arg.Any<CancellationToken>()).Returns([c]);
        _crypto.Decrypt("enc", "k").Returns("token");
        _plaid.RemoveItemAsync("token", Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("PLAID_ERROR")));

        var report = await Run().RunAsync(InactivityRun.On, Now, CancellationToken.None);

        Assert.Equal((0, 1), (report.Disconnects, report.DisconnectFailures));
        await _items.DidNotReceive().MarkDisconnectedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task On_UnverifiedOwner_IsLoggedNotTouched()
    {
        var c = Candidate(61, 3, 6, verified: false);
        _items.ListForInactivityCheckAsync(Arg.Any<CancellationToken>()).Returns([c]);

        var report = await Run().RunAsync(InactivityRun.On, Now, CancellationToken.None);

        Assert.Equal((0, 1), (report.Disconnects, report.Skipped));
        await _plaid.DidNotReceive().RemoveItemAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task On_DisconnectsAtMostTheCap()
    {
        var rows = Enumerable.Range(0, InactivityRun.MaxDisconnectsPerRun + 3).Select(_ => Candidate(61, 3, 6)).ToList();
        _items.ListForInactivityCheckAsync(Arg.Any<CancellationToken>()).Returns(rows);
        _crypto.Decrypt("enc", "k").Returns("token");

        var report = await Run().RunAsync(InactivityRun.On, Now, CancellationToken.None);

        Assert.Equal((InactivityRun.MaxDisconnectsPerRun, 3), (report.Disconnects, report.Skipped));
    }

    [Fact]
    public async Task On_AdminsAreToldWhenAMembersLinkGoes()
    {
        var c = Candidate(61, 3, 6);
        var admin = new User { Id = Guid.NewGuid(), Email = "admin@example.com", IsVerified = true };
        _profiles.ListPeopleAsync(c.Item.BudgetProfileId, Arg.Any<CancellationToken>()).Returns([
            new BudgetPerson { Id = 1, UserId = admin.Id, UserName = "Admin", Role = "admin", IsActive = true },
            new BudgetPerson { Id = 2, UserId = c.Owner.Id, UserName = "Owner", Role = "collaborator", IsActive = true },
        ]);
        _users.GetByIdAsync(admin.Id, Arg.Any<CancellationToken>()).Returns(admin);
        _items.ListForInactivityCheckAsync(Arg.Any<CancellationToken>()).Returns([c]);
        _crypto.Decrypt("enc", "k").Returns("token");

        await Run().RunAsync(InactivityRun.On, Now, CancellationToken.None);

        await _email.Received(1).SendAsync("admin@example.com", Arg.Is<string>(s => s.Contains("was disconnected")), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
