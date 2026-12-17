namespace WellSpent.Application.AppVersion;

public sealed record AppVersionPolicyDto(string Platform, int MinimumBuild, string UpdateUrl);
