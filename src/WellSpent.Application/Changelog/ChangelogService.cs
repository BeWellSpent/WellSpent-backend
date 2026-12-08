using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Changelog;

public sealed class ChangelogService(
    Domain.Abstractions.IChangelogRepository changelog,
    SuperuserGuard superuser)
{
    /// <summary>ReleasedAt null means "now" — publishing normally happens at release time.</summary>
    public async Task<ChangelogReleaseDto> CreateChangelogRelease(Guid userId, string component, string rawVersion, DateTime? releasedAt, List<CreateChangelogItemInput> rawItems, CancellationToken ct)
    {
        await superuser.EnsureSuperuserAsync(userId, ct);

        if (!ChangelogConstants.ValidComponents.Contains(component))
        {
            throw new AppValidationException("must be one of web, ios, server");
        }

        var version = rawVersion.Trim();
        if (version.Length == 0)
        {
            throw new AppValidationException("version is required");
        }
        if (version.EnumerateRunes().Count() > ChangelogConstants.MaxVersionLength)
        {
            throw new AppValidationException("version is too long");
        }

        // A release with nothing to say should not be published — it would
        // show a reader an empty "what's new", which is worse than nothing.
        if (rawItems.Count == 0)
        {
            throw new AppValidationException("at least one item is required");
        }

        var items = new List<ChangelogItem>(rawItems.Count);
        for (var i = 0; i < rawItems.Count; i++)
        {
            var changeType = rawItems[i].ChangeType;
            if (!ChangelogConstants.ValidChangeTypes.Contains(changeType))
            {
                throw new AppValidationException("must be one of added, fixed, changed");
            }
            var summary = LocalizedTextValidator.ValidateAndTrim(rawItems[i].Summary, ChangelogConstants.MaxSummaryLength, "summary");
            items.Add(new ChangelogItem { ChangeType = changeType, Summary = summary, Position = i });
        }

        var release = new ChangelogRelease
        {
            Component = component,
            Version = version,
            ReleasedAt = releasedAt?.ToUniversalTime() ?? DateTime.UtcNow,
            CreatedBy = userId,
            Items = items,
        };

        // The repository maps the unique (component, version) violation to a
        // DuplicateException — republishing a version has to fail loudly, not
        // list it twice.
        var created = await changelog.CreateReleaseAsync(release, ct);
        return created.ToDto();
    }

    /// <summary>
    /// Authenticated but not superuser-gated — the reader-facing call behind the
    /// "what's new" prompt and the Help browser. Components empty means every
    /// component.
    /// </summary>
    public async Task<ChangelogListResult> ListChangelog(IReadOnlyList<string> components, int limitPerComponent, CancellationToken ct)
    {
        foreach (var c in components)
        {
            if (!ChangelogConstants.ValidComponents.Contains(c))
            {
                throw new AppValidationException($"unknown component: {c}");
            }
        }

        var limit = limitPerComponent > 0 ? limitPerComponent : ChangelogConstants.DefaultReleasesPerComponent;
        var releases = await changelog.ListReleasesWithItemsAsync(components, ct);

        // The repository orders by component then releasedAt/createdAt DESC,
        // so truncating here is a running count per component rather than a
        // sort — mirrors the Go service doing this in application code
        // instead of a SQL window function, since it's a display cap, not a
        // query concern.
        var perComponent = new Dictionary<string, int>();
        var kept = new List<Domain.Entities.ChangelogRelease>();
        foreach (var r in releases)
        {
            var count = perComponent.GetValueOrDefault(r.Component);
            if (count >= limit)
            {
                continue;
            }
            perComponent[r.Component] = count + 1;
            kept.Add(r);
        }

        return new ChangelogListResult(kept.ToDtos(), ChangelogConstants.ServerVersion);
    }
}

public sealed record CreateChangelogItemInput(string ChangeType, Dictionary<string, string> Summary);



/// <summary>
/// Publishes one release and all its items as one atomic save (EF Core wraps
/// a single SaveChanges in an implicit transaction) — see
/// IChangelogRepository.CreateReleaseAsync's doc comment for how this differs
/// from Go's unwrapped per-item loop.
/// </summary>
