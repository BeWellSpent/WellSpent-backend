using WellSpent.Domain.Entities;

namespace WellSpent.Domain.Abstractions;

public interface IChangelogRepository
{
    /// <summary>
    /// Releases for the given components (empty means every component),
    /// ordered by component then releasedAt/createdAt descending, each with
    /// its Items already populated and ordered by position.
    /// </summary>
    Task<List<ChangelogRelease>> ListReleasesWithItemsAsync(IReadOnlyList<string> components, CancellationToken ct);

    /// <summary>
    /// Saves the release and its items in one database transaction.
    /// </summary>
    Task<ChangelogRelease> CreateReleaseAsync(ChangelogRelease release, CancellationToken ct);
}
