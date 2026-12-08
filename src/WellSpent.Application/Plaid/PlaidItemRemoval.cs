using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Plaid;

/// <summary>Removes a link at Plaid. Used by every disconnect, so a link is never marked disconnected while still live at the bank.</summary>
public sealed class PlaidItemRemoval(IPlaidClient plaid, ICryptoService crypto, IOptions<AuthOptions> options, ILogger<PlaidItemRemoval> logger)
{
    /// <summary>True once Plaid no longer holds the link (removed now, already gone, or no token to remove it with); false when Plaid refused.</summary>
    public async Task<bool> RemoveAsync(PlaidItem item, CancellationToken ct)
    {
        string decrypted;
        try
        {
            decrypted = crypto.Decrypt(item.AccessToken, options.Value.EncryptionKey);
        }
        catch (Exception ex)
        {
            // Nothing can be removed at Plaid without the token; the link is dead to us either way.
            logger.LogError(ex, "plaid.decrypt_access_token_failed_during_disconnect plaid_item_id={PlaidItemId}", item.Id);
            return true;
        }

        try
        {
            await plaid.RemoveItemAsync(decrypted, ct);
            return true;
        }
        catch (Exception ex) when (AlreadyGone(ex))
        {
            logger.LogInformation("plaid.remove_item_already_gone plaid_item_id={PlaidItemId}", item.Id);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.remove_item_at_plaid_failed plaid_item_id={PlaidItemId}", item.Id);
            return false;
        }
    }

    /// <summary>Plaid answers an item it no longer holds with ITEM_NOT_FOUND or INVALID_ACCESS_TOKEN: nothing left to remove.</summary>
    private static bool AlreadyGone(Exception ex) =>
        ex.Message.Contains("ITEM_NOT_FOUND", StringComparison.Ordinal) || ex.Message.Contains("INVALID_ACCESS_TOKEN", StringComparison.Ordinal);
}
