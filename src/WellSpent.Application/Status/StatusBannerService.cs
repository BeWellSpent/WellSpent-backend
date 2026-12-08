using WellSpent.Application.Common;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Status;

public sealed class StatusBannerService(
    IStatusBannerRepository banners,
    SuperuserGuard superuser)
{
    /// <summary>StartsAt null means "now" — the case that matters when something is on fire.</summary>
    public async Task<StatusBannerDto> CreateStatusBanner(Guid userId, string rawSeverity, Dictionary<string, string> rawMessage, DateTime? rawStartsAt, DateTime rawEndsAt, CancellationToken ct)
    {
        await superuser.EnsureSuperuserAsync(userId, ct);

        var severity = rawSeverity.Trim().ToLowerInvariant();
        if (!StatusBannerConstants.ValidSeverities.Contains(severity))
        {
            throw new AppValidationException("severity must be one of: info, warning, critical");
        }

        var message = LocalizedTextValidator.ValidateAndTrim(rawMessage, StatusBannerConstants.MaxMessageLength, "message");

        var startsAt = rawStartsAt?.ToUniversalTime() ?? DateTime.UtcNow;
        if (rawEndsAt == default)
        {
            throw new AppValidationException("ends_at is required");
        }
        var endsAt = rawEndsAt.ToUniversalTime();
        if (endsAt <= startsAt)
        {
            throw new AppValidationException("ends_at must be after starts_at");
        }
        // A banner whose window has already closed would be written and never
        // seen — almost certainly a timezone mistake under pressure, so it's
        // rejected rather than silently accepted.
        if (endsAt <= DateTime.UtcNow)
        {
            throw new AppValidationException("ends_at must be in the future");
        }

        var created = await banners.CreateAsync(new StatusBanner
        {
            Severity = severity,
            Message = message,
            StartsAt = startsAt,
            EndsAt = endsAt,
            CreatedBy = userId,
        }, ct);

        return created.ToDto();
    }

    /// <summary>Takes a banner down ahead of schedule by moving ends_at to now. Rows are never deleted — what was announced, and when, is worth keeping.</summary>
    public async Task<StatusBannerDto> ExpireStatusBanner(Guid userId, Guid bannerId, CancellationToken ct)
    {
        await superuser.EnsureSuperuserAsync(userId, ct);
        var expired = await banners.ExpireAsync(bannerId, ct);
        return expired.ToDto();
    }

    /// <summary>Public — no auth required. Null means nothing is live, which is the normal state, not an error.</summary>
    public async Task<StatusBannerDto?> GetActiveStatusBanner(CancellationToken ct)
    {
        try
        {
            var banner = await banners.GetActiveAsync(ct);
            return banner.ToDto();
        }
        catch (NotFoundException)
        {
            return null;
        }
    }

    public async Task<List<StatusBannerDto>> ListStatusBanners(Guid userId, int rawLimit, CancellationToken ct)
    {
        await superuser.EnsureSuperuserAsync(userId, ct);

        var limit = rawLimit > 0 ? rawLimit : StatusBannerConstants.DefaultListLimit;
        var rows = await banners.ListAsync(limit, ct);
        return rows.ToDtos();
    }
}
