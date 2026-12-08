using Microsoft.Extensions.Logging;
using WellSpent.Domain.Abstractions;

namespace WellSpent.Application.Auth;

/// <summary>Records sign-ins and app use on the user. Never fails a login or refresh: a failed write is logged and skipped.</summary>
public static class UserActivity
{
    /// <summary>last_active_at moves at most this often, so a session refresh every 15 minutes writes a few times a day.</summary>
    public static readonly TimeSpan Throttle = TimeSpan.FromHours(1);

    public static async Task RecordLoginAsync(IUserRepository users, Guid userId, ILogger logger, CancellationToken ct)
    {
        try
        {
            await users.RecordLoginAsync(userId, DateTimeOffset.UtcNow, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "auth.record_login_failed user_id={UserId}", userId);
        }
    }

    public static async Task RecordActivityAsync(IUserRepository users, Guid userId, ILogger logger, CancellationToken ct)
    {
        try
        {
            await users.RecordActivityAsync(userId, DateTimeOffset.UtcNow, Throttle, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "auth.record_activity_failed user_id={UserId}", userId);
        }
    }
}
