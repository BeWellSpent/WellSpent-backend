using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Plaid.DisconnectPlaid;

public sealed record DisconnectPlaidCommand(Guid UserId, Guid ConnectionId) : IRequest<Unit>;

/// <summary>Removes the connection at Plaid, then marks it disconnected. If Plaid refuses, the connection stays as it was and the caller is told, so "disconnected" never hides a live bank link.</summary>
public sealed class DisconnectPlaidCommandHandler(
    PlaidAccessGuard plaidAccess,
    IPlaidItemRepository items,
    IPlaidClient plaid,
    ICryptoService crypto,
    IOptions<AuthOptions> options,
    ILogger<DisconnectPlaidCommandHandler> logger) : IRequestHandler<DisconnectPlaidCommand, Unit>
{
    public async Task<Unit> Handle(DisconnectPlaidCommand request, CancellationToken ct)
    {
        await plaidAccess.RequireUsAsync(request.UserId, ct);
        var item = await items.GetByIdAsync(request.ConnectionId, ct);
        if (item.UserId != request.UserId)
        {
            throw new ForbiddenException("access denied");
        }

        string? decrypted = null;
        try
        {
            decrypted = crypto.Decrypt(item.AccessToken, options.Value.EncryptionKey);
        }
        catch (Exception ex)
        {
            // Nothing can be removed at Plaid without the token; the link is dead to us either way.
            logger.LogError(ex, "plaid.decrypt_access_token_failed_during_disconnect plaid_item_id={PlaidItemId}", item.Id);
        }

        if (decrypted is not null)
        {
            try
            {
                await plaid.RemoveItemAsync(decrypted, ct);
            }
            catch (Exception ex) when (AlreadyGone(ex))
            {
                logger.LogInformation("plaid.remove_item_already_gone plaid_item_id={PlaidItemId}", item.Id);
            }
            catch (Exception ex)
            {
                // Saying "disconnected" while the bank link is still live would be a lie; the user retries.
                logger.LogError(ex, "plaid.remove_item_at_plaid_failed plaid_item_id={PlaidItemId}", item.Id);
                throw new AppValidationException("Couldn't disconnect from your bank right now. Try again in a moment.");
            }
        }

        await items.UpdateStatusAsync(request.ConnectionId, "disconnected", ct);
        return Unit.Value;
    }

    /// <summary>Plaid answers an item it no longer holds with ITEM_NOT_FOUND or INVALID_ACCESS_TOKEN: nothing left to remove.</summary>
    private static bool AlreadyGone(Exception ex) =>
        ex.Message.Contains("ITEM_NOT_FOUND", StringComparison.Ordinal) || ex.Message.Contains("INVALID_ACCESS_TOKEN", StringComparison.Ordinal);
}
