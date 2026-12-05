namespace WellSpent.Domain.Entities;

/// <summary>A transfer, or a few, the app cannot place by itself; the user decides what they were.</summary>
public sealed class TransferSuggestion
{
    public const string Pair = "pair", Group = "group";
    public const string Pending = "pending", Resolved = "resolved";
    public const string MyAccounts = "my_accounts", Income = "income", Refund = "refund", Dismiss = "dismiss";

    public Guid Id { get; set; }
    public Guid BudgetProfileId { get; set; }
    public required string Kind { get; set; }

    /// <summary>"in" (money arrived) or "out"; null for a pair, which has one of each.</summary>
    public string? Direction { get; set; }

    public string Description { get; set; } = "";
    public string Status { get; set; } = Pending;
    public string? Resolution { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public Guid? ResolvedBy { get; set; }
    public List<TransferSuggestionTransaction> Items { get; set; } = [];
}

public sealed class TransferSuggestionTransaction
{
    public Guid SuggestionId { get; set; }
    public Guid TransactionId { get; set; }
}
