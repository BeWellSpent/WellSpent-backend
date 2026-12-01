using WellSpent.Domain.Entities;

namespace WellSpent.Application.Changelog;

public static class ChangelogMapping
{
    public static ChangelogItemDto ToDto(this ChangelogItem i) => new(i.ChangeType, new Dictionary<string, string>(i.Summary));

    public static ChangelogReleaseDto ToDto(this ChangelogRelease r) =>
        new(r.Id, r.Component, r.Version, r.ReleasedAt, r.Items.Select(ToDto).ToList(), r.CreatedAt);

    public static List<ChangelogReleaseDto> ToDtos(this IEnumerable<ChangelogRelease>? rows) => (rows ?? []).Select(ToDto).ToList();
}
