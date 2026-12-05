using WellSpent.Application.Common;

namespace WellSpent.Application.TransferSuggestions;

public sealed record TransferSuggestionRowDto(Guid Id, string Name, Money Amount, DateOnly? Date, Guid? PaymentMethodId, string Account);

/// <summary>Total is what moved: a pair's one amount, or a group's rows added up without their signs.</summary>
public sealed record TransferSuggestionDto(
    Guid Id, string Kind, string? Direction, string Description, Money Total, DateTimeOffset CreatedAt, List<TransferSuggestionRowDto> Rows);
