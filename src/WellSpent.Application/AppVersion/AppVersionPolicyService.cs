using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.AppVersion;

/// <summary>
/// The minimum build a client must be on. Operator-set, never derived from the newest build: it is raised by hand
/// once that build is installable, otherwise every user would be locked out. The `app_version_policy` row wins;
/// the old env vars are the fallback when there is no row or the database cannot be read. A policy that is
/// incomplete or malformed is ignored (and logged), so a typo can never block people who have nowhere to go.
/// </summary>
public sealed class AppVersionPolicyService(
    IAppVersionPolicyRepository repository,
    IMemoryCache cache,
    IOptions<AppVersionOptions> options,
    ILogger<AppVersionPolicyService> logger)
{
    public const string Ios = "ios";
    public const string Android = "android";

    private static readonly string[] AllowedUrlSchemes = ["https", "itms-beta", "itms-apps"];
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(10);

    /// <summary>Null means nothing is enforced for the platform, which is the normal state.</summary>
    public async Task<AppVersionPolicyDto?> GetPolicyAsync(string rawPlatform, CancellationToken ct)
    {
        var platform = rawPlatform.Trim().ToLowerInvariant();
        if (platform is not (Ios or Android))
        {
            throw new AppValidationException("platform must be one of: ios, android");
        }
        // Android has no client yet; its policy is added here when it does.
        if (platform != Ios) return null;

        var row = await cache.GetOrCreateAsync($"app_version_policy:{platform}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheFor;
            try
            {
                return await repository.FindAsync(platform, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fail open on the env vars rather than 500 the launch gate every client asks first.
                logger.LogError(ex, "app_version.policy_load_failed platform={Platform}", platform);
                entry.AbsoluteExpirationRelativeToNow = RetryAfterFailure;
                return null;
            }
        });

        return row is not null
            ? Validate(platform, row.MinimumBuild.ToString(), row.UpdateUrl)
            : Validate(platform, options.Value.IosMinimumBuild.Trim(), options.Value.IosUpdateUrl.Trim());
    }

    private AppVersionPolicyDto? Validate(string platform, string minimumRaw, string url)
    {
        if (minimumRaw.Length == 0 && url.Length == 0) return null;

        if (!int.TryParse(minimumRaw, out var minimum) || minimum < 1)
        {
            logger.LogWarning("app_version.policy_ignored platform={Platform} reason=invalid_minimum_build", platform);
            return null;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !AllowedUrlSchemes.Contains(uri.Scheme))
        {
            logger.LogWarning("app_version.policy_ignored platform={Platform} minimum_build={MinimumBuild} reason=invalid_update_url", platform, minimum);
            return null;
        }

        return new AppVersionPolicyDto(platform, minimum, url);
    }
}
