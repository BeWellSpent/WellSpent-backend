using Microsoft.Extensions.Logging;
using WellSpent.Application.Common;
using WellSpent.Application.Users;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Budgets;

public sealed class BudgetProfileService(
    IBudgetProfileRepository profiles,
    IUserRepository users,
    ITransactionRepository transactions,
    IFixedExpenseRepository fixedExpenses,
    TaxReserveRecalculator taxReserve,
    PeriodPlanSnapshotter snapshotter,
    ILogger<BudgetProfileService> logger,
    BudgetAccessGuard access)
{
    public async Task<CreateBudgetProfileResult> CreateBudgetProfile(Guid userId, string name, string cycle, CancellationToken ct)
    {
        // Only one owned budget profile per user, regardless of plan tier — a
        // user can still be a *member* of other people's shared budgets
        // without limit; this only caps how many they can own.
        var owned = await profiles.ListByUserIdAsync(userId, ct);
        if (owned.Count > 0)
        {
            throw new AppValidationException("you already have a budget — only one budget profile is allowed per account");
        }

        if (await profiles.ExistsByNameAndUserAsync(name, userId, ct))
        {
            throw new DuplicateException("budget_profile", "name", name);
        }

        var owner = await users.GetByIdAsync(userId, ct);
        var profile = await profiles.CreateAsync(new BudgetProfile
        {
            UserId = userId,
            Name = name,
            Cycle = cycle,
            CountryCode = owner.CountryCode,
        }, ct);

        // Auto-add budget owner as the first person on the profile.
        try
        {
            await profiles.AddPersonAsync(new BudgetPerson
            {
                BudgetProfileId = profile.Id,
                UserName = UserDisplayRules.DisplayName(owner),
                UserId = userId,
                Color = "",
                Role = "admin",
            }, ct);
        }
        catch (Exception ex)
        {
            // The owner isn't on their own budget: no payment methods can be
            // attributed and the people list opens empty.
            logger.LogError(ex, "budget_profile.create.add_owner_failed profile_id={ProfileId} user_id={UserId}", profile.Id, userId);
        }

        // Create the first period immediately. Non-fatal: profile was
        // created, period creation failed.
        BudgetPeriod? period = null;
        try
        {
            period = await BudgetPeriodRollover.CreateNextPeriodAsync(profiles, transactions, fixedExpenses, taxReserve, snapshotter, logger, profile, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "budget_profile.create.first_period_failed profile_id={ProfileId}", profile.Id);
        }

        return new CreateBudgetProfileResult(profile.ToDto(), period is null ? null : period.ToDto());
    }

    /// <summary>Owner only (#157): an admin can run the budget but not destroy it for everyone.</summary>
    public async Task DeleteBudgetProfile(Guid userId, Guid id, CancellationToken ct)
    {
        await access.EnsureOwnerAsync(id, userId, ct);

        // Best-effort: a failure here must not block the delete the user
        // asked for. The worst case is an unreachable row, not a budget that
        // refuses to go away.
        List<Guid> paymentMethodIds = [];
        var listFailed = false;
        try
        {
            paymentMethodIds = await profiles.ListPaymentMethodIdsByBudgetProfileAsync(id, ct);
        }
        catch
        {
            listFailed = true;
        }

        await profiles.DeleteAsync(id, ct);

        if (!listFailed && paymentMethodIds.Count > 0)
        {
            try
            {
                await profiles.DeletePaymentMethodsByIdsAsync(paymentMethodIds, ct);
            }
            catch
            {
                // Unreachable rows, not a failed delete — matches Go.
            }
        }
    }

    public async Task<BudgetProfileDto> GetBudgetProfile(Guid userId, Guid id, CancellationToken ct)
    {
        var profile = await access.EnsureMemberAsync(id, userId, ct);
        return profile.ToDto();
    }

    public async Task<List<BudgetProfileDto>> ListBudgetProfiles(Guid userId, CancellationToken ct)
    {
        var rows = await profiles.ListByUserOrMemberAsync(userId, ct);
        return rows.ToDtos();
    }

    /// <summary>Admin-only — changes what every member's future periods are planned at.</summary>
    public async Task<BudgetProfileDto> SetBudgetAutoUpdatePlannedAmount(Guid userId, Guid budgetProfileId, bool enabled, CancellationToken ct)
    {
        await access.EnsureAdminAsync(budgetProfileId, userId, ct);
        var profile = await profiles.SetAutoUpdatePlannedAmountAsync(budgetProfileId, enabled, ct);
        return profile.ToDto();
    }

    public async Task<BudgetProfileDto> UpdateBudgetProfile(Guid userId, Guid id, string name, string cycle, CancellationToken ct)
    {
        await access.EnsureAdminAsync(id, userId, ct);
        var profile = await profiles.UpdateAsync(id, name, cycle, ct);
        return profile.ToDto();
    }

    /// <summary>
    /// Writes the caller's own presentation settings. No role check: a Viewer
    /// may still choose how they look at the budget. Matched on (profile, userId)
    /// in the repository, so this cannot reach another member — which is also
    /// why this command takes no person id.
    /// </summary>
    public async Task<BudgetPersonDto> UpdateMyBudgetPreferences(Guid userId, Guid budgetProfileId, string? planChartType, string? overviewChartType, CancellationToken ct)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        var person = await profiles.UpdatePersonPreferencesAsync(
            budgetProfileId, userId, planChartType, overviewChartType, ct);
        return person.ToDto();
    }

    /// <summary>Personal setting — EnsureMemberAsync, not EnsureAdminAsync.</summary>
    public async Task<BudgetPersonDto> UpdateMyFocusedViewPreference(Guid userId, Guid budgetProfileId, bool enabled, CancellationToken ct)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        var person = await profiles.UpdatePersonFocusedViewPreferenceAsync(budgetProfileId, userId, enabled, ct);
        return person.ToDto();
    }

    /// <summary>Personal setting — EnsureMemberAsync, not EnsureAdminAsync.</summary>
    public async Task<BudgetPersonDto> UpdateMyManualMatchReviewPreference(Guid userId, Guid budgetProfileId, bool enabled, CancellationToken ct)
    {
        await access.EnsureMemberAsync(budgetProfileId, userId, ct);
        var person = await profiles.UpdatePersonManualMatchReviewPreferenceAsync(budgetProfileId, userId, enabled, ct);
        return person.ToDto();
    }
}

public sealed record CreateBudgetProfileResult(BudgetProfileDto Profile, BudgetPeriodDto? Period);

/// <summary>
/// Two steps rather than one, in this order, because payment methods are the
/// one thing reachable from a budget that does not carry a budget_profile_id
/// of its own — they are user-scoped and belong to the budget only through
/// budget_person_id. So they are read *before* the delete (that link is the
/// only way to find them, and it is about to be cut) and removed *after* it
/// (transaction.payment_method_id and savings_source.payment_method_id have
/// no ON DELETE, so those rows have to go with the profile first). Mirrors
/// Go's BudgetProfileService.Delete exactly (see budget-creation-flow.md).
/// </summary>
