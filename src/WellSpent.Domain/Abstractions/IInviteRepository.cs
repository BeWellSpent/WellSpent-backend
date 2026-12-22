using WellSpent.Domain.Entities;

namespace WellSpent.Domain.Abstractions;

public interface IInviteRepository
{
    Task<BudgetInvite> CreateAsync(BudgetInvite invite, CancellationToken ct);
    Task<BudgetInvite> GetByTokenAsync(Guid token, CancellationToken ct);
    Task<BudgetInvite> GetByIdAsync(Guid id, CancellationToken ct);
    Task<List<BudgetInvite>> ListByProfileAsync(Guid profileId, CancellationToken ct);
    Task<BudgetInvite> UpdateStatusAsync(Guid id, string status, CancellationToken ct);
    /// <summary>Invites a user created since <paramref name="since"/>, whatever their status: every one sent an email.</summary>
    Task<int> CountByInviterSinceAsync(Guid invitedBy, DateTime since, CancellationToken ct);
    Task<int> CountByProfileSinceAsync(Guid budgetProfileId, DateTime since, CancellationToken ct);
}
