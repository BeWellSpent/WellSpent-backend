using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using WellSpent.Domain.Entities;

namespace WellSpent.Infrastructure.Persistence;

public sealed class TransferSuggestionEntityConfiguration : IEntityTypeConfiguration<TransferSuggestion>
{
    public void Configure(EntityTypeBuilder<TransferSuggestion> b)
    {
        b.ToTable("transfer_suggestion");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()").ValueGeneratedOnAdd();
        b.Property(x => x.BudgetProfileId).HasColumnName("budget_profile_id");
        b.Property(x => x.Kind).HasColumnName("kind").IsRequired();
        b.Property(x => x.Direction).HasColumnName("direction");
        b.Property(x => x.Description).HasColumnName("description");
        b.Property(x => x.Status).HasColumnName("status").IsRequired();
        b.Property(x => x.Resolution).HasColumnName("resolution");
        b.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()").ValueGeneratedOnAdd();
        b.Property(x => x.ResolvedAt).HasColumnName("resolved_at");
        b.Property(x => x.ResolvedBy).HasColumnName("resolved_by");
        b.HasMany(x => x.Items).WithOne().HasForeignKey(i => i.SuggestionId);
    }
}

public sealed class TransferSuggestionTransactionEntityConfiguration : IEntityTypeConfiguration<TransferSuggestionTransaction>
{
    public void Configure(EntityTypeBuilder<TransferSuggestionTransaction> b)
    {
        b.ToTable("transfer_suggestion_transaction");
        b.HasKey(x => new { x.SuggestionId, x.TransactionId });
        b.Property(x => x.SuggestionId).HasColumnName("suggestion_id");
        b.Property(x => x.TransactionId).HasColumnName("transaction_id");
    }
}
