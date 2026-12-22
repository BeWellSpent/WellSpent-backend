using WellSpent.Domain.Entities;

namespace WellSpent.Infrastructure.Persistence;

// Dapper.AOT cannot read timestamptz into DateTimeOffset (Npgsql hands back DateTime), so entities that carry
// one are read through these rows and converted here. Each row mirrors SqlColumns' list for its entity.
internal static class UtcTime
{
    public static DateTimeOffset? Offset(DateTime? value) => value is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;
}

internal class PlaidItemRow
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid BudgetProfileId { get; set; }
    public string AccessToken { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string? InstitutionId { get; set; }
    public string? InstitutionName { get; set; }
    public string Status { get; set; } = "";
    public string? Cursor { get; set; }
    public DateTime? LastSyncedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastManualResyncAt { get; set; }
    public string? DisconnectReason { get; set; }
    public DateTime? DisconnectedAt { get; set; }
    public int InactivityNoticeStage { get; set; }
    public DateTime? InactivityNoticeAt { get; set; }

    public PlaidItem ToEntity() => new()
    {
        Id = Id, UserId = UserId, BudgetProfileId = BudgetProfileId, AccessToken = AccessToken, ItemId = ItemId,
        InstitutionId = InstitutionId, InstitutionName = InstitutionName, Status = Status, Cursor = Cursor,
        LastSyncedAt = LastSyncedAt, CreatedAt = CreatedAt, LastManualResyncAt = LastManualResyncAt,
        DisconnectReason = DisconnectReason, DisconnectedAt = UtcTime.Offset(DisconnectedAt),
        InactivityNoticeStage = InactivityNoticeStage, InactivityNoticeAt = UtcTime.Offset(InactivityNoticeAt),
    };
}

internal sealed class UserRow
{
    public Guid Id { get; set; }
    public string Email { get; set; } = "";
    public string? HashedPassword { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public bool IsActive { get; set; }
    public bool IsSuperuser { get; set; }
    public bool IsVerified { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastLoggedInAt { get; set; }
    public DateTime? LastActiveAt { get; set; }
    public string? CountryCode { get; set; }
    public string? StateCode { get; set; }
    public string FilingStatus { get; set; } = "";
    public int TaxPaymentFrequency { get; set; }
    public string Language { get; set; } = "";
    public string Currency { get; set; } = "";
    public Guid? EmailVerificationToken { get; set; }
    public DateTime? EmailVerificationExpiresAt { get; set; }
    public DateTime? EmailVerificationLastSentAt { get; set; }
    public string Status { get; set; } = "";
    public DateTime? ActiveUntil { get; set; }
    public string Plan { get; set; } = "";
    public string AccountType { get; set; } = "";
    public bool Attested { get; set; }

    public User ToEntity() => new()
    {
        Id = Id, Email = Email, HashedPassword = HashedPassword, FirstName = FirstName, LastName = LastName,
        IsActive = IsActive, IsSuperuser = IsSuperuser, IsVerified = IsVerified, CreatedAt = CreatedAt,
        LastLoggedInAt = UtcTime.Offset(LastLoggedInAt), LastActiveAt = UtcTime.Offset(LastActiveAt),
        CountryCode = CountryCode, StateCode = StateCode, FilingStatus = FilingStatus, TaxPaymentFrequency = TaxPaymentFrequency,
        Language = Language, Currency = Currency, EmailVerificationToken = EmailVerificationToken,
        EmailVerificationExpiresAt = EmailVerificationExpiresAt, EmailVerificationLastSentAt = EmailVerificationLastSentAt,
        Status = Status, ActiveUntil = ActiveUntil, Plan = Plan, AccountType = AccountType, Attested = Attested,
    };
}

internal sealed class TransferSuggestionRow
{
    public Guid Id { get; set; }
    public Guid BudgetProfileId { get; set; }
    public string Kind { get; set; } = "";
    public string? Direction { get; set; }
    public string Description { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Resolution { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public Guid? ResolvedBy { get; set; }

    public TransferSuggestion ToEntity() => new()
    {
        Id = Id, BudgetProfileId = BudgetProfileId, Kind = Kind, Direction = Direction, Description = Description,
        Status = Status, Resolution = Resolution, CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc)),
        ResolvedAt = UtcTime.Offset(ResolvedAt), ResolvedBy = ResolvedBy,
    };
}

internal sealed class PaymentMethodRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int? PaymentTypeId { get; set; }
    public Guid? UserId { get; set; }
    public int? BudgetPersonId { get; set; }
    public string Color { get; set; } = "";
    public string? Alias { get; set; }
    public bool IsActive { get; set; }
    public string? PlaidAccountId { get; set; }
    public Guid? PlaidItemId { get; set; }
    public decimal? BalanceOwed { get; set; }
    public DateTime? BalanceAsOf { get; set; }
    public string? BalanceSource { get; set; }

    public PaymentMethod ToEntity() => new()
    {
        Id = Id, Name = Name, PaymentTypeId = PaymentTypeId, UserId = UserId, BudgetPersonId = BudgetPersonId, Color = Color,
        Alias = Alias, IsActive = IsActive, PlaidAccountId = PlaidAccountId, PlaidItemId = PlaidItemId,
        BalanceOwed = BalanceOwed, BalanceAsOf = UtcTime.Offset(BalanceAsOf), BalanceSource = BalanceSource,
    };
}
