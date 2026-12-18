using Microsoft.EntityFrameworkCore;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Infrastructure.Persistence;

public sealed class AppVersionPolicyRepository(WellSpentDbContext db) : IAppVersionPolicyRepository
{
    public Task<AppVersionPolicy?> FindAsync(string platform, CancellationToken ct) =>
        db.AppVersionPolicies.AsNoTracking().FirstOrDefaultAsync(p => p.Platform == platform, ct);
}
