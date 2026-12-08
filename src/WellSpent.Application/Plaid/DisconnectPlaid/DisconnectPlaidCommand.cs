using MediatR;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Plaid.DisconnectPlaid;

public sealed record DisconnectPlaidCommand(Guid UserId, Guid ConnectionId) : IRequest<Unit>;

/// <summary>Removes the connection at Plaid, then marks it disconnected. If Plaid refuses, the connection stays as it was and the caller is told, so "disconnected" never hides a live bank link.</summary>
public sealed class DisconnectPlaidCommandHandler(
    PlaidAccessGuard plaidAccess,
    IPlaidItemRepository items,
    PlaidItemRemoval removal) : IRequestHandler<DisconnectPlaidCommand, Unit>
{
    public async Task<Unit> Handle(DisconnectPlaidCommand request, CancellationToken ct)
    {
        await plaidAccess.RequireUsAsync(request.UserId, ct);
        var item = await items.GetByIdAsync(request.ConnectionId, ct);
        if (item.UserId != request.UserId)
        {
            throw new ForbiddenException("access denied");
        }

        if (!await removal.RemoveAsync(item, ct))
        {
            // Saying "disconnected" while the bank link is still live would be a lie; the user retries.
            throw new AppValidationException("Couldn't disconnect from your bank right now. Try again in a moment.");
        }

        await items.MarkDisconnectedAsync(request.ConnectionId, "user", DateTimeOffset.UtcNow, ct);
        return Unit.Value;
    }
}
