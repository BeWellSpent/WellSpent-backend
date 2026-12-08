using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Common;
using WellSpent.Application.PaymentMethods;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.PaymentMethods;

public sealed class PaymentTypeMappingTests
{
    [Theory]
    [InlineData(1, "cash")]
    [InlineData(2, "credit")]
    [InlineData(3, "debit")]
    [InlineData(4, "digital_wallet")]
    [InlineData(5, "bank_transfer")]
    [InlineData(6, "crypto")]
    [InlineData(7, "investment")]
    [InlineData(8, "other")]
    [InlineData(0, "unspecified")]
    [InlineData(null, "unspecified")]
    public void ToName_MatchesSeededOrder(int? id, string expected) =>
        Assert.Equal(expected, PaymentTypeMapping.ToName(id));

    [Theory]
    [InlineData("credit", 2)]
    [InlineData("other", 8)]
    [InlineData("bogus", 0)]
    public void ToId_RoundTrips(string name, int expected) =>
        Assert.Equal(expected, PaymentTypeMapping.ToId(name));
}

public sealed class PaymentMethodTests
{
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private BudgetAccessGuard Access => new(_profiles);

    [Fact]
    public async Task List_ReturnsMappedMethods()
    {
        var userId = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = userId, Name = "x" });
        _transactions.ListPaymentMethodsAsync(profileId, Arg.Any<CancellationToken>()).Returns([
            new PaymentMethod { Id = Guid.NewGuid(), Name = "Chase Visa", PaymentTypeId = 2, BudgetPersonId = 3 },
        ]);

        var result = await new PaymentMethodService(_transactions, Access, _profiles, null!).ListPaymentMethods(userId, profileId, CancellationToken.None);

        Assert.Single(result);
        Assert.Equal("credit", result[0].Type);
        Assert.Equal(3, result[0].BudgetPersonId);
    }

    [Fact]
    public async Task Create_ZeroBudgetPersonId_Throws()
    {
        var userId = Guid.NewGuid();

        await Assert.ThrowsAsync<AppValidationException>(() => new PaymentMethodService(_transactions, Access, _profiles, NullLogger<PaymentMethodService>.Instance)
            .CreatePaymentMethod(userId, "Cash", "cash", 0, "", ct: CancellationToken.None));
    }

    [Fact]
    public async Task Create_Success_SetsUserIdToCaller()
    {
        var userId = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        _profiles.GetPersonByIdAsync(3, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = 3, BudgetProfileId = profileId, Role = "collaborator" });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = userId, Name = "x" });
        PaymentMethod? captured = null;
        _transactions.CreatePaymentMethodAsync(Arg.Any<PaymentMethod>(), Arg.Any<CancellationToken>())
            .Returns(ci => { captured = ci.Arg<PaymentMethod>(); return captured; });

        var result = await new PaymentMethodService(_transactions, Access, _profiles, NullLogger<PaymentMethodService>.Instance)
            .CreatePaymentMethod(userId, "Chase Visa", "credit", 3, "#123", ct: CancellationToken.None);

        Assert.Equal("credit", result.Type);
        Assert.Equal(userId, captured!.UserId);
        Assert.Equal(2, captured.PaymentTypeId);
    }

    [Fact]
    public async Task Update_LinkedToPerson_RequiresCollaboratorOnThatPersonsBudget()
    {
        var methodId = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        var viewerId = Guid.NewGuid();
        _transactions.GetPaymentMethodAsync(methodId, Arg.Any<CancellationToken>())
            .Returns(new PaymentMethod { Id = methodId, Name = "x", BudgetPersonId = 5 });
        _profiles.GetPersonByIdAsync(5, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 5, BudgetProfileId = profileId, Role = "collaborator" });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = Guid.NewGuid(), Name = "x" });
        _profiles.GetPersonByUserIdAsync(profileId, viewerId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 9, BudgetProfileId = profileId, UserId = viewerId, Role = "viewer" });

        await Assert.ThrowsAsync<ForbiddenException>(() => new PaymentMethodService(_transactions, Access, _profiles, null!)
            .UpdatePaymentMethod(viewerId, methodId, "x", "#000", "", CancellationToken.None));
    }

    [Fact]
    public async Task Update_UnlinkedMethod_OnlyOwnerAllowed()
    {
        var methodId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var strangerId = Guid.NewGuid();
        _transactions.GetPaymentMethodAsync(methodId, Arg.Any<CancellationToken>())
            .Returns(new PaymentMethod { Id = methodId, Name = "Cash", UserId = ownerId, BudgetPersonId = null });

        await Assert.ThrowsAsync<ForbiddenException>(() => new PaymentMethodService(_transactions, Access, _profiles, null!)
            .UpdatePaymentMethod(strangerId, methodId, "Cash", "#000", "", CancellationToken.None));
    }

    [Fact]
    public async Task Update_EmptyAlias_ClearsIt()
    {
        var methodId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        _transactions.GetPaymentMethodAsync(methodId, Arg.Any<CancellationToken>())
            .Returns(new PaymentMethod { Id = methodId, Name = "Cash", UserId = ownerId, Alias = "Old alias" });
        string? capturedAlias = "unset";
        _transactions.UpdatePaymentMethodAsync(methodId, "Cash", "#000", Arg.Do<string?>(a => capturedAlias = a), Arg.Any<CancellationToken>())
            .Returns(new PaymentMethod { Id = methodId, Name = "Cash", UserId = ownerId });

        await new PaymentMethodService(_transactions, Access, _profiles, null!)
            .UpdatePaymentMethod(ownerId, methodId, "Cash", "#000", "", CancellationToken.None);

        Assert.Null(capturedAlias);
    }

    [Fact]
    public async Task Delete_RequiresCollaboratorOnGivenProfile_ThenVerifiesBothIdsExist()
    {
        var profileId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var replacementId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = ownerId, Name = "x" });
        _transactions.GetPaymentMethodAsync(id, Arg.Any<CancellationToken>()).Returns(new PaymentMethod { Id = id, Name = "x", BudgetPersonId = 1 });
        _transactions.GetPaymentMethodAsync(replacementId, Arg.Any<CancellationToken>()).Returns(new PaymentMethod { Id = replacementId, Name = "y", BudgetPersonId = 2 });
        _profiles.GetPersonByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = 1, BudgetProfileId = profileId, Role = "collaborator" });
        _profiles.GetPersonByIdAsync(2, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = 2, BudgetProfileId = profileId, Role = "collaborator" });

        await new PaymentMethodService(_transactions, Access, _profiles, NullLogger<PaymentMethodService>.Instance)
            .DeletePaymentMethod(ownerId, id, replacementId, profileId, CancellationToken.None);

        await _transactions.Received(1).DeletePaymentMethodAndReassignAsync(id, replacementId, profileId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_NonCollaborator_ThrowsForbidden_NeverTouchesPaymentMethods()
    {
        var profileId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var viewerId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>())
            .Returns(new BudgetProfile { Id = profileId, UserId = ownerId, Name = "x" });
        _profiles.GetPersonByUserIdAsync(profileId, viewerId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 2, BudgetProfileId = profileId, UserId = viewerId, Role = "viewer" });

        await Assert.ThrowsAsync<ForbiddenException>(() => new PaymentMethodService(_transactions, Access, _profiles, NullLogger<PaymentMethodService>.Instance)
            .DeletePaymentMethod(viewerId, Guid.NewGuid(), Guid.NewGuid(), profileId, CancellationToken.None));

        await _transactions.DidNotReceive().GetPaymentMethodAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private PaymentMethodService Service() => new(_transactions, Access, _profiles, NullLogger<PaymentMethodService>.Instance);

    private void CallerIsNotOnBudget(Guid profileId, Guid callerId)
    {
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = Guid.NewGuid(), Name = "x" });
        _profiles.GetPersonByUserIdAsync(profileId, callerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPerson>(new NotFoundException("budget_person", callerId.ToString())));
    }

    [Fact]
    public async Task List_NonMember_IsRefused_NeverReadsMethods()
    {
        var profileId = Guid.NewGuid();
        var strangerId = Guid.NewGuid();
        CallerIsNotOnBudget(profileId, strangerId);

        await Assert.ThrowsAsync<NotFoundException>(() => Service().ListPaymentMethods(strangerId, profileId, CancellationToken.None));

        await _transactions.DidNotReceive().ListPaymentMethodsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_NonMemberOfPersonsBudget_IsForbidden_NothingCreated()
    {
        var profileId = Guid.NewGuid();
        var strangerId = Guid.NewGuid();
        _profiles.GetPersonByIdAsync(7, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = 7, BudgetProfileId = profileId, Role = "collaborator" });
        CallerIsNotOnBudget(profileId, strangerId);

        await Assert.ThrowsAsync<ForbiddenException>(() => Service().CreatePaymentMethod(strangerId, "Planted", "cash", 7, "", ct: CancellationToken.None));

        await _transactions.DidNotReceive().CreatePaymentMethodAsync(Arg.Any<PaymentMethod>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_ViewerOnPersonsBudget_IsForbidden()
    {
        var profileId = Guid.NewGuid();
        var viewerId = Guid.NewGuid();
        _profiles.GetPersonByIdAsync(7, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = 7, BudgetProfileId = profileId, Role = "collaborator" });
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = Guid.NewGuid(), Name = "x" });
        _profiles.GetPersonByUserIdAsync(profileId, viewerId, Arg.Any<CancellationToken>())
            .Returns(new BudgetPerson { Id = 9, BudgetProfileId = profileId, UserId = viewerId, Role = "viewer" });

        await Assert.ThrowsAsync<ForbiddenException>(() => Service().CreatePaymentMethod(viewerId, "x", "cash", 7, "", ct: CancellationToken.None));
    }

    [Fact]
    public async Task Create_UnknownPerson_IsForbidden_NotNotFound()
    {
        _profiles.GetPersonByIdAsync(999, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<BudgetPerson>(new NotFoundException("budget_person", "999")));

        await Assert.ThrowsAsync<ForbiddenException>(() => Service().CreatePaymentMethod(Guid.NewGuid(), "x", "cash", 999, "", ct: CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]   // the method being deleted is another budget's
    [InlineData(false)]  // the replacement is another budget's
    public async Task Delete_MethodFromAnotherBudget_IsNotFound_NothingChanged(bool foreignMethodIsTheDeletedOne)
    {
        var profileId = Guid.NewGuid();
        var otherProfileId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var replacementId = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = ownerId, Name = "x" });
        _transactions.GetPaymentMethodAsync(id, Arg.Any<CancellationToken>()).Returns(new PaymentMethod { Id = id, Name = "a", BudgetPersonId = 1 });
        _transactions.GetPaymentMethodAsync(replacementId, Arg.Any<CancellationToken>()).Returns(new PaymentMethod { Id = replacementId, Name = "b", BudgetPersonId = 2 });
        _profiles.GetPersonByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = 1, BudgetProfileId = foreignMethodIsTheDeletedOne ? otherProfileId : profileId, Role = "collaborator" });
        _profiles.GetPersonByIdAsync(2, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = 2, BudgetProfileId = foreignMethodIsTheDeletedOne ? profileId : otherProfileId, Role = "collaborator" });

        await Assert.ThrowsAsync<NotFoundException>(() => Service().DeletePaymentMethod(ownerId, id, replacementId, profileId, CancellationToken.None));

        await _transactions.DidNotReceive().DeletePaymentMethodAndReassignAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_MethodWithNoPerson_IsNotFound()
    {
        var profileId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var id = Guid.NewGuid();
        _profiles.GetByIdAsync(profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = profileId, UserId = ownerId, Name = "x" });
        _transactions.GetPaymentMethodAsync(id, Arg.Any<CancellationToken>()).Returns(new PaymentMethod { Id = id, Name = "orphan", BudgetPersonId = null });

        await Assert.ThrowsAsync<NotFoundException>(() => Service().DeletePaymentMethod(ownerId, id, Guid.NewGuid(), profileId, CancellationToken.None));
    }
}
