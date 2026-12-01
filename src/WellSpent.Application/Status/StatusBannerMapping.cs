using WellSpent.Domain.Entities;

namespace WellSpent.Application.Status;

public static class StatusBannerMapping
{
    public static StatusBannerDto ToDto(this StatusBanner b) =>
        new(b.Id, b.Severity, new Dictionary<string, string>(b.Message), b.StartsAt, b.EndsAt, b.CreatedAt);

    public static List<StatusBannerDto> ToDtos(this IEnumerable<StatusBanner>? rows) => (rows ?? []).Select(ToDto).ToList();
}
