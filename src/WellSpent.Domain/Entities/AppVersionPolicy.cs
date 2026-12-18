namespace WellSpent.Domain.Entities;

/// <summary>Maps 1:1 to the `app_version_policy` table: the lowest build a platform's client may run.</summary>
public sealed class AppVersionPolicy
{
    public required string Platform { get; set; }
    public int MinimumBuild { get; set; }
    public required string UpdateUrl { get; set; }
    public DateTime UpdatedAt { get; set; }
}
