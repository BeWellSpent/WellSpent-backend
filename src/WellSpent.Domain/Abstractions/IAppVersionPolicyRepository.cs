using WellSpent.Domain.Entities;

namespace WellSpent.Domain.Abstractions;

public interface IAppVersionPolicyRepository
{
    /// <summary>The platform's policy, or null when none is set (the normal state).</summary>
    Task<AppVersionPolicy?> FindAsync(string platform, CancellationToken ct);
}
