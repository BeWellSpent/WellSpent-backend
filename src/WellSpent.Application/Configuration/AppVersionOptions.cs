namespace WellSpent.Application.Configuration;

/// <summary>
/// The minimum-build policy per platform, as raw operator-set config (see AuthOptions for why this indirection
/// exists). Raw strings: validation, and the decision to ignore a bad value, live in AppVersionPolicyService.
/// </summary>
public sealed class AppVersionOptions
{
    public string IosMinimumBuild { get; set; } = "";
    public string IosUpdateUrl { get; set; } = "";
}
