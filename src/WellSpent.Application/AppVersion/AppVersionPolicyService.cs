using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.AppVersion;

/// <summary>
/// The minimum build a client must be on. Operator-set config, never derived from the newest build: it is raised
/// by hand once that build is installable, otherwise every user would be locked out. A policy that is incomplete or
/// malformed is ignored (and logged), so a typo can never block people who have nowhere to go.
/// </summary>
public sealed class AppVersionPolicyService(IOptions<AppVersionOptions> options, ILogger<AppVersionPolicyService> logger)
{
    public const string Ios = "ios";
    public const string Android = "android";

    private static readonly string[] AllowedUrlSchemes = ["https", "itms-beta", "itms-apps"];

    /// <summary>Null means nothing is enforced for the platform, which is the normal state.</summary>
    public AppVersionPolicyDto? GetPolicy(string rawPlatform)
    {
        var platform = rawPlatform.Trim().ToLowerInvariant();
        if (platform is not (Ios or Android))
        {
            throw new AppValidationException("platform must be one of: ios, android");
        }
        // Android has no client yet; its policy is added here when it does.
        if (platform != Ios) return null;

        var minimumRaw = options.Value.IosMinimumBuild.Trim();
        var url = options.Value.IosUpdateUrl.Trim();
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
