using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using WellSpent.Application.Common;
using WellSpent.Application.TransferSuggestions.ResolveTransferSuggestion;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;
using Xunit;

namespace WellSpent.Application.Tests.TransferSuggestions;

public class ResolveTransferSuggestionTests
{
    private readonly IBudgetProfileRepository _profiles = Substitute.For<IBudgetProfileRepository>();
    private readonly ITransferSuggestionRepository _suggestions = Substitute.For<ITransferSuggestionRepository>();
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _profileId = Guid.NewGuid();

    public ResolveTransferSuggestionTests() =>
        _profiles.GetByIdAsync(_profileId, Arg.Any<CancellationToken>()).Returns(new BudgetProfile { Id = _profileId, UserId = _owner, Name = "B", Cycle = "monthly" });

    private ResolveTransferSuggestionCommandHandler Handler() =>
        new(new BudgetAccessGuard(_profiles), _suggestions, _transactions, NullLogger<ResolveTransferSuggestionCommandHandler>.Instance);

    private TransferSuggestion Suggestion(string kind, string? direction, params Guid[] rows)
    {
        var s = new TransferSuggestion
        {
            Id = Guid.NewGuid(), BudgetProfileId = _profileId, Kind = kind, Direction = direction,
            Items = rows.Select(r => new TransferSuggestionTransaction { TransactionId = r }).ToList(),
        };
        _suggestions.GetAsync(s.Id, Arg.Any<CancellationToken>()).Returns(s);
        return s;
    }

    [Fact]
    public async Task MyAccounts_MarksEveryRowAsOwnTransfer_AndResolvesIt()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var s = Suggestion(TransferSuggestion.Pair, null, a, b);

        await Handler().Handle(new ResolveTransferSuggestionCommand(_owner, s.Id, TransferSuggestion.MyAccounts), CancellationToken.None);

        await _transactions.Received(1).SetFlowAsync(a, TransactionFlow.OwnTransfer, Arg.Any<CancellationToken>());
        await _transactions.Received(1).SetFlowAsync(b, TransactionFlow.OwnTransfer, Arg.Any<CancellationToken>());
        await _suggestions.Received(1).MarkResolvedAsync(s.Id, TransferSuggestion.MyAccounts, _owner, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LeftOutRows_AreNotChanged()
    {
        var keep = Guid.NewGuid(); var skip = Guid.NewGuid();
        var s = Suggestion(TransferSuggestion.Group, "in", keep, skip);

        await Handler().Handle(new ResolveTransferSuggestionCommand(_owner, s.Id, TransferSuggestion.MyAccounts, [skip]), CancellationToken.None);

        await _transactions.Received(1).SetFlowAsync(keep, TransactionFlow.OwnTransfer, Arg.Any<CancellationToken>());
        await _transactions.DidNotReceive().SetFlowAsync(skip, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dismiss_ChangesNoTransaction()
    {
        var s = Suggestion(TransferSuggestion.Pair, null, Guid.NewGuid(), Guid.NewGuid());

        await Handler().Handle(new ResolveTransferSuggestionCommand(_owner, s.Id, TransferSuggestion.Dismiss), CancellationToken.None);

        await _transactions.DidNotReceive().SetFlowAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _suggestions.Received(1).MarkResolvedAsync(s.Id, TransferSuggestion.Dismiss, _owner, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(TransferSuggestion.Income, TransactionFlow.Income)]
    [InlineData(TransferSuggestion.Refund, TransactionFlow.Refund)]
    public async Task AMoneyInGroup_CanBeIncomeOrARefund(string resolution, string flow)
    {
        var row = Guid.NewGuid();
        var s = Suggestion(TransferSuggestion.Group, "in", row);

        await Handler().Handle(new ResolveTransferSuggestionCommand(_owner, s.Id, resolution), CancellationToken.None);

        await _transactions.Received(1).SetFlowAsync(row, flow, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(TransferSuggestion.Pair, null, TransferSuggestion.Income)]
    [InlineData(TransferSuggestion.Group, "out", TransferSuggestion.Refund)]
    [InlineData(TransferSuggestion.Group, "in", "nonsense")]
    public async Task AnAnswerThatDoesNotFit_IsRefused(string kind, string? direction, string resolution)
    {
        var s = Suggestion(kind, direction, Guid.NewGuid());

        await Assert.ThrowsAsync<AppValidationException>(() => Handler().Handle(new ResolveTransferSuggestionCommand(_owner, s.Id, resolution), CancellationToken.None));
        await _transactions.DidNotReceive().SetFlowAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnAlreadyAnsweredSuggestion_CannotBeAnsweredAgain()
    {
        var s = Suggestion(TransferSuggestion.Pair, null, Guid.NewGuid(), Guid.NewGuid());
        s.Status = TransferSuggestion.Resolved;

        await Assert.ThrowsAsync<AppValidationException>(() => Handler().Handle(new ResolveTransferSuggestionCommand(_owner, s.Id, TransferSuggestion.MyAccounts), CancellationToken.None));
    }

    [Fact]
    public async Task AViewer_CannotAnswer()
    {
        var viewer = Guid.NewGuid();
        _profiles.GetPersonByUserIdAsync(_profileId, viewer, Arg.Any<CancellationToken>()).Returns(new BudgetPerson { Id = 1, BudgetProfileId = _profileId, UserId = viewer, Role = "viewer" });
        var s = Suggestion(TransferSuggestion.Pair, null, Guid.NewGuid(), Guid.NewGuid());

        await Assert.ThrowsAsync<ForbiddenException>(() => Handler().Handle(new ResolveTransferSuggestionCommand(viewer, s.Id, TransferSuggestion.MyAccounts), CancellationToken.None));
    }
}
