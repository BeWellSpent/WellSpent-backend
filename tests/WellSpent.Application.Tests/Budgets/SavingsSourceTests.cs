using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Budgets;
using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.Budgets;

public sealed class SavingsSourceTests
{
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private BudgetAccessGuard Access => new(_profiles);

    private SavingsService AddHandler => new(Access, _profiles, NullLogger<SavingsService>.Instance);
    private SavingsService UpdateHandler => new(Access, _profiles, NullLogger<SavingsService>.Instance);
    private SavingsService DeleteHandler => new(Access, _profiles, NullLogger<SavingsService>.Instance);

    private (Guid AdminId, Guid ProfileId) SetUpOwner()
    {
        var profileId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = adminId, Name = "x" });
        return (adminId, profileId);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task Add_InvalidPaymentDaysCount_Throws(int count)
    {
        var (adminId, profileId) = SetUpOwner();
        var days = Enumerable.Range(1, count).ToArray();

        await Assert.ThrowsAsync<AppValidationException>(() => AddHandler
            .AddSavingsSource(adminId, profileId, "Emergency fund", new Money(200, 0), null, null, days, CancellationToken.None));
    }

    [Theory]
    [InlineData(1, "monthly")]
    [InlineData(2, "bi_weekly")]
    [InlineData(4, "weekly")]
    public async Task Add_ValidPaymentDaysCount_InfersFrequency(int count, string expectedFrequency)
    {
        var (adminId, profileId) = SetUpOwner();
        var days = Enumerable.Range(1, count).ToArray();
        _profiles.AddSavingsSourceAsync(Arg.Any<SavingsSource>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<SavingsSource>());

        var result = await AddHandler
            .AddSavingsSource(adminId, profileId, "Emergency fund", new Money(200, 0), null, null, days, CancellationToken.None);

        Assert.Equal(expectedFrequency, result.Frequency);
    }

    [Fact]
    public async Task Add_WithPaymentMethod_InfersPersonFromIt()
    {
        var (adminId, profileId) = SetUpOwner();
        var pmId = Guid.NewGuid();
        _profiles.GetPaymentMethodBudgetPersonIdAsync(pmId, Arg.Any<CancellationToken>()).Returns(42);
        SavingsSource? captured = null;
        _profiles.AddSavingsSourceAsync(Arg.Any<SavingsSource>(), Arg.Any<CancellationToken>())
            .Returns(ci => { captured = ci.Arg<SavingsSource>(); return captured; });

        await AddHandler
            .AddSavingsSource(adminId, profileId, "Emergency fund", new Money(200, 0), null, pmId, [1], CancellationToken.None);

        Assert.Equal(42, captured!.BudgetPersonId);
    }

    [Fact]
    public async Task Add_UnknownPaymentMethod_Throws()
    {
        var (adminId, profileId) = SetUpOwner();
        var pmId = Guid.NewGuid();
        _profiles.GetPaymentMethodBudgetPersonIdAsync(pmId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int?>(new NotFoundException("payment_method", pmId.ToString())));

        await Assert.ThrowsAsync<NotFoundException>(() => AddHandler
            .AddSavingsSource(adminId, profileId, "Emergency fund", new Money(200, 0), null, pmId, [1], CancellationToken.None));
    }

    [Fact]
    public async Task Update_NoPaymentDays_IsAllowed_AndFallsBackToMonthly()
    {
        var (adminId, profileId) = SetUpOwner();
        _profiles.GetSavingsSourceAsync(1, profileId, Arg.Any<CancellationToken>())
            .Returns(new SavingsSource { Id = 1, BudgetProfileId = profileId, Name = "x", Frequency = "weekly" });
        SavingsSource? captured = null;
        _profiles.UpdateSavingsSourceAsync(Arg.Any<SavingsSource>(), Arg.Any<CancellationToken>())
            .Returns(ci => { captured = ci.Arg<SavingsSource>(); return captured; });

        await UpdateHandler
            .UpdateSavingsSource(adminId, 1, profileId, "x", new Money(200, 0), null, null, [], CancellationToken.None);

        Assert.Equal("monthly", captured!.Frequency);
        Assert.Empty(captured.PaymentDays);
    }

    [Fact]
    public async Task Add_WithNoPaymentDays_IsAllowed()
    {
        var (adminId, profileId) = SetUpOwner();
        _profiles.AddSavingsSourceAsync(Arg.Any<SavingsSource>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<SavingsSource>());

        var result = await AddHandler
            .AddSavingsSource(adminId, profileId, "Emergency fund", new Money(200, 0), null, null, [], CancellationToken.None);

        Assert.Equal("Emergency fund", result.Name);
    }

    [Fact]
    public async Task Add_WithBudgetPersonId_UsesThatPerson_OverThePaymentMethodsPerson()
    {
        var (adminId, profileId) = SetUpOwner();
        var pmId = Guid.NewGuid();
        _profiles.GetPaymentMethodBudgetPersonIdAsync(pmId, Arg.Any<CancellationToken>()).Returns(42);
        _profiles.GetPersonAsync(7, profileId, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = 7, BudgetProfileId = profileId, Role = "collaborator" });
        SavingsSource? captured = null;
        _profiles.AddSavingsSourceAsync(Arg.Any<SavingsSource>(), Arg.Any<CancellationToken>())
            .Returns(ci => { captured = ci.Arg<SavingsSource>(); return captured; });

        await AddHandler
            .AddSavingsSource(adminId, profileId, "Emergency fund", new Money(200, 0), 7, pmId, [], CancellationToken.None);

        Assert.Equal(7, captured!.BudgetPersonId);
    }

    [Fact]
    public async Task Add_PersonFromAnotherBudget_Throws_AndNothingIsSaved()
    {
        var (adminId, profileId) = SetUpOwner();
        _profiles.GetPersonAsync(9, profileId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPerson>(new NotFoundException("budget_person", "9")));

        await Assert.ThrowsAsync<NotFoundException>(() => AddHandler
            .AddSavingsSource(adminId, profileId, "Emergency fund", new Money(200, 0), 9, null, [], CancellationToken.None));
        await _profiles.DidNotReceive().AddSavingsSourceAsync(Arg.Any<SavingsSource>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Add_NoPersonAndNoPaymentMethod_IsUnattributed()
    {
        var (adminId, profileId) = SetUpOwner();
        SavingsSource? captured = null;
        _profiles.AddSavingsSourceAsync(Arg.Any<SavingsSource>(), Arg.Any<CancellationToken>())
            .Returns(ci => { captured = ci.Arg<SavingsSource>(); return captured; });

        await AddHandler
            .AddSavingsSource(adminId, profileId, "Emergency fund", new Money(200, 0), null, null, [], CancellationToken.None);

        Assert.Null(captured!.BudgetPersonId);
    }

    [Fact]
    public async Task Update_WithBudgetPersonId_ChangesThePerson()
    {
        var (adminId, profileId) = SetUpOwner();
        _profiles.GetSavingsSourceAsync(1, profileId, Arg.Any<CancellationToken>())
            .Returns(new SavingsSource { Id = 1, BudgetProfileId = profileId, Name = "x", BudgetPersonId = 3 });
        _profiles.GetPersonAsync(7, profileId, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = 7, BudgetProfileId = profileId, Role = "collaborator" });
        SavingsSource? captured = null;
        _profiles.UpdateSavingsSourceAsync(Arg.Any<SavingsSource>(), Arg.Any<CancellationToken>())
            .Returns(ci => { captured = ci.Arg<SavingsSource>(); return captured; });

        await UpdateHandler
            .UpdateSavingsSource(adminId, 1, profileId, "x", new Money(300, 0), 7, null, [], CancellationToken.None);

        Assert.Equal(7, captured!.BudgetPersonId);
        Assert.Equal(300m, captured.Amount);
    }

    [Fact]
    public async Task Update_NotFound_Throws()
    {
        var (adminId, profileId) = SetUpOwner();
        _profiles.GetSavingsSourceAsync(99, profileId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SavingsSource>(new NotFoundException("savings_source", "99")));

        await Assert.ThrowsAsync<NotFoundException>(() => UpdateHandler
            .UpdateSavingsSource(adminId, 99, profileId, "x", new Money(200, 0), null, null, [1], CancellationToken.None));
    }

    [Fact]
    public async Task List_Member_Succeeds()
    {
        var (adminId, profileId) = SetUpOwner();
        _profiles.ListSavingsSourcesAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new SavingsSource { Id = 1, BudgetProfileId = profileId, Name = "Fund", Amount = 100m, Frequency = "monthly", PaymentDays = [1] },
        ]);

        var result = await new SavingsService(Access, _profiles, NullLogger<SavingsService>.Instance)
            .ListSavingsSources(adminId, profileId, CancellationToken.None);

        Assert.Single(result);
        Assert.Equal("Fund", result[0].Name);
    }

    [Fact]
    public async Task Delete_ViewerForbidden()
    {
        var (_, profileId) = SetUpOwner();
        var viewerId = Guid.NewGuid();
        _profiles.GetPersonByUserIdAsync(profileId, viewerId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 1, BudgetProfileId = profileId, UserId = viewerId, Role = "viewer" });

        await Assert.ThrowsAsync<ForbiddenException>(() => DeleteHandler
            .DeleteSavingsSource(viewerId, 1, profileId, CancellationToken.None));
    }

    [Fact]
    public async Task Delete_Collaborator_Succeeds()
    {
        var (adminId, profileId) = SetUpOwner();
        _profiles.GetSavingsSourceAsync(1, profileId, Arg.Any<CancellationToken>())
            .Returns(new SavingsSource { Id = 1, BudgetProfileId = profileId, Name = "x" });

        await DeleteHandler
            .DeleteSavingsSource(adminId, 1, profileId, CancellationToken.None);

        await _profiles.Received(1).DeleteSavingsSourceAsync(1, profileId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Add_LegacyPaymentMethodLeadingToAnotherBudgetsPerson_IsRefused_AndNothingIsAdded()
    {
        var (adminId, profileId) = SetUpOwner();
        var pm = Guid.NewGuid();
        _profiles.GetPaymentMethodBudgetPersonIdAsync(pm, Arg.Any<CancellationToken>()).Returns(55);
        _profiles.GetPersonAsync(55, profileId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPerson>(new NotFoundException("budget_person", "55")));

        await Assert.ThrowsAsync<NotFoundException>(() => AddHandler
            .AddSavingsSource(adminId, profileId, "Fund", new Money(200, 0), null, pm, [1], CancellationToken.None));

        await _profiles.DidNotReceiveWithAnyArgs().AddSavingsSourceAsync(default!, default);
    }
}
