using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using WellSpent.Domain.Entities;

namespace WellSpent.Infrastructure.Persistence;

/// <summary>Maps 1:1 to the `app_version_policy` table.</summary>
public sealed class AppVersionPolicyEntityConfiguration : IEntityTypeConfiguration<AppVersionPolicy>
{
    public void Configure(EntityTypeBuilder<AppVersionPolicy> b)
    {
        b.ToTable("app_version_policy");
        b.HasKey(x => x.Platform);
        b.Property(x => x.Platform).HasColumnName("platform");
        b.Property(x => x.MinimumBuild).HasColumnName("minimum_build");
        b.Property(x => x.UpdateUrl).HasColumnName("update_url").IsRequired();
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
    }
}
