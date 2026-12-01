using WellSpent.Application.Users;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Tests.Users;

public class UserMappingTests
{
    private static User NewUser() => new()
    {
        Id = Guid.NewGuid(), Email = "a@b.com", FirstName = "Ann", LastName = "Lee", IsActive = true, CreatedAt = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
        CountryCode = "US", StateCode = "CA", FilingStatus = "2", TaxPaymentFrequency = 3, Language = "es", Currency = "EUR", Plan = "pro",
    };

    [Fact]
    public void ToDto_CopiesPlainFieldsAndParsesFilingStatus()
    {
        var user = NewUser();
        var dto = user.ToDto();

        Assert.Equal((user.Id, "a@b.com", "Ann", "Lee", true, "US", "CA", 2, 3, "es", "EUR", "pro"),
            (dto.Id, dto.Email, dto.FirstName, dto.LastName, dto.IsActive, dto.CountryCode, dto.StateCode, dto.FilingStatus, dto.TaxPaymentFrequency, dto.Language, dto.Currency, dto.Plan));
        Assert.Equal(user.CreatedAt, dto.CreatedAt);
    }

    [Fact]
    public void ToDto_DerivesVerifiedAndApplePrivateEmail()
    {
        var unverified = NewUser();
        Assert.False(unverified.ToDto().IsVerified);

        var testAccount = NewUser();
        testAccount.AccountType = "test";
        Assert.True(testAccount.ToDto().IsVerified);

        var apple = NewUser();
        apple.Email = "X@PrivateRelay.AppleID.com";
        Assert.True(apple.ToDto().HasApplePrivateEmail);
    }

    [Fact]
    public void ToDto_UnparseableFilingStatusIsUnspecified() =>
        Assert.Equal(0, new User { Email = "a@b.com", FilingStatus = "" }.ToDto().FilingStatus);
}
