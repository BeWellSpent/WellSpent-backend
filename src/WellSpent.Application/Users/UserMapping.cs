using WellSpent.Domain.Entities;

namespace WellSpent.Application.Users;

public static class UserMapping
{
    /// <summary>IsVerified, FilingStatus and HasApplePrivateEmail are derived (see <see cref="UserDisplayRules"/>), not copied from same-named columns.</summary>
    public static UserDto ToDto(this User u) =>
        new(u.Id, u.Email, u.FirstName, u.LastName, u.IsActive, UserDisplayRules.IsVerificationSatisfied(u), u.CreatedAt,
            u.CountryCode, u.StateCode, UserDisplayRules.ParseFilingStatus(u.FilingStatus), u.TaxPaymentFrequency,
            u.Language, u.Currency, u.Plan, UserDisplayRules.IsApplePrivateEmail(u.Email));
}
