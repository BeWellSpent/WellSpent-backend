using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Budgets;

public sealed class BudgetPeopleService(
    BudgetAccessGuard access,
    IBudgetProfileRepository profiles,
    IUserRepository users)
{
    public async Task<List<BudgetPersonDto>> AddBudgetPeople(Guid userId, Guid budgetProfileId, List<NewBudgetPersonInput> people, CancellationToken ct)
    {
        var profile = await access.EnsureAdminAsync(budgetProfileId, userId, ct);

        // Free tier: max 2 active people per budget.
        var owner = await users.GetByIdAsync(profile.UserId, ct);
        if (owner.Plan == "free")
        {
            var existing = await profiles.ListPeopleAsync(budgetProfileId, ct);
            if (existing.Count + people.Count > 2)
            {
                throw new AppValidationException("free tier: budget is limited to 2 people; upgrade to Pro for unlimited members");
            }
        }

        var results = new List<BudgetPerson>();
        foreach (var p in people)
        {
            // Country constraint: if the person being added is a registered
            // user, they must be in the same country as the budget profile.
            if (p.UserId is { } pid)
            {
                var person = await users.GetByIdAsync(pid, ct);
                if (profile.CountryCode is not null && person.CountryCode is not null && person.CountryCode != profile.CountryCode)
                {
                    throw new AppValidationException("all budget members must be in the same country");
                }
            }

            if (await profiles.ExistsPersonAsync(budgetProfileId, p.UserName, ct))
            {
                throw new DuplicateException("person", "name", p.UserName);
            }

            var role = p.UserId is not null ? "collaborator" : "unspecified";
            var added = await profiles.AddPersonAsync(new BudgetPerson
            {
                BudgetProfileId = budgetProfileId,
                UserName = p.UserName,
                UserId = p.UserId,
                Color = p.Color,
                Role = role,
            }, ct);
            results.Add(added);
        }

        return results.ToDtos();
    }

    public async Task<List<BudgetPersonDto>> ListBudgetPeople(Guid userId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        var rows = await profiles.ListPeopleAsync(budgetProfileId, ct);
        return rows.ToDtos();
    }

    public async Task RemoveBudgetPerson(Guid userId, Guid budgetProfileId, int personId, int replacementPersonId, Guid? replacementPaymentMethodId, CancellationToken ct)
    {
        var profile = await access.EnsureAdminAsync(budgetProfileId, userId, ct);
        var person = await profiles.GetPersonAsync(personId, budgetProfileId, ct);

        // Protect the profile owner from removal.
        if (person.UserId is { } pid && pid == profile.UserId)
        {
            throw new AppValidationException("budget owner cannot be removed");
        }

        if (replacementPersonId == 0)
        {
            await profiles.SoftRemovePersonAsync(personId, budgetProfileId, ct);
            return;
        }

        // Throws NotFoundException if the replacement doesn't belong to this profile.
        await profiles.GetPersonAsync(replacementPersonId, budgetProfileId, ct);

        await profiles.SoftRemovePersonAndReassignAsync(
            personId, budgetProfileId,
            replacementPaymentMethodId ?? Guid.Empty, replacementPersonId, ct);
    }

    public async Task<BudgetPersonDto> UpdateBudgetPerson(Guid userId, Guid budgetProfileId, int personId, string color, CancellationToken ct)
    {
        await access.EnsureAdminAsync(budgetProfileId, userId, ct);
        var person = await profiles.UpdatePersonColorAsync(personId, budgetProfileId, color, ct);
        return person.ToDto();
    }

    public async Task<BudgetPersonDto> UpdateBudgetPersonRole(Guid userId, Guid budgetProfileId, int personId, string role, CancellationToken ct)
    {
        await access.EnsureAdminAsync(budgetProfileId, userId, ct);
        var person = await profiles.UpdatePersonRoleAsync(personId, budgetProfileId, role, ct);
        return person.ToDto();
    }
}

public sealed record NewBudgetPersonInput(string UserName, Guid? UserId, string Color);
