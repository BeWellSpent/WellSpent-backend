using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Common;
using WellSpent.Application.Configuration;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Plaid.ExchangePublicToken;

public sealed record ExchangePublicTokenCommand(Guid UserId, Guid BudgetProfileId, string PublicToken)
    : IRequest<PlaidConnectionDto>;

/// <summary>Mirrors Go's PlaidService.ExchangePublicToken. GetAccounts/GetInstitutionName failures are swallowed — the item is already stored, and payment methods can be created later via RefreshPlaidAccounts.</summary>
public sealed class ExchangePublicTokenCommandHandler(
    PlaidAccessGuard plaidAccess,
    BudgetAccessGuard budgetAccess,
    IPlaidItemRepository items,
    IPlaidClient plaid,
    ICryptoService crypto,
    IOptions<AuthOptions> options,
    PlaidPaymentMethodSync paymentMethodSync,
    PlaidItemSync itemSync,
    ILogger<ExchangePublicTokenCommandHandler> logger) : IRequestHandler<ExchangePublicTokenCommand, PlaidConnectionDto>
{
    public async Task<PlaidConnectionDto> Handle(ExchangePublicTokenCommand request, CancellationToken ct)
    {
        await plaidAccess.RequireUsAsync(request.UserId, ct);
        await plaidAccess.RequireProOrLifetimeAsync(request.UserId, ct);
        await budgetAccess.EnsureMemberForbiddenAsync(request.BudgetProfileId, request.UserId, ct);

        var exchanged = await plaid.ExchangePublicTokenAsync(request.PublicToken, ct);
        var encryptedToken = crypto.Encrypt(exchanged.AccessToken, options.Value.EncryptionKey);

        var accounts = new List<PlaidLinkedAccount>();
        var institutionId = "";
        try
        {
            var result = await plaid.GetAccountsAsync(exchanged.AccessToken, ct);
            accounts = result.Accounts;
            institutionId = result.InstitutionId;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "plaid.get_accounts_failed item_id={ItemId}", exchanged.ItemId);
        }

        string? institutionName = null;
        if (!string.IsNullOrEmpty(institutionId))
        {
            try
            {
                var name = await plaid.GetInstitutionNameAsync(institutionId, ct);
                if (!string.IsNullOrEmpty(name))
                {
                    institutionName = name;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "plaid.get_institution_name_failed institution_id={InstitutionId}", institutionId);
            }
        }

        await RejectIfInstitutionAlreadyLinkedAsync(request, exchanged, institutionId, ct);

        var item = await items.CreateAsync(new PlaidItem
        {
            UserId = request.UserId,
            BudgetProfileId = request.BudgetProfileId,
            AccessToken = encryptedToken,
            ItemId = exchanged.ItemId,
            InstitutionId = string.IsNullOrEmpty(institutionId) ? null : institutionId,
            InstitutionName = institutionName,
        }, ct);

        var created = await paymentMethodSync.CreateMissingPaymentMethodsAsync(item, request.UserId, accounts, ct);
        await paymentMethodSync.ApplyBalancesAsync(item, accounts, ct);
        logger.LogInformation(
            "plaid.item_connected plaid_item_id={PlaidItemId} item_id={ItemId} institution={InstitutionName} user_id={UserId} payment_methods_created={PaymentMethodsCreated}",
            item.Id, item.ItemId, institutionName ?? "", request.UserId, created);

        // Awaited so transactions are there when the app reloads, and so the instance stays alive to finish.
        await itemSync.SyncItemAsync(item.Id);

        return PlaidConnectionMapping.ToDto(item);
    }

    /// <summary>A second link to a bank this user already has on the budget would import its history twice. Drop the new item at Plaid and point to Manage accounts instead.</summary>
    private async Task RejectIfInstitutionAlreadyLinkedAsync(ExchangePublicTokenCommand request, PlaidExchangedToken exchanged, string institutionId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(institutionId)) return;

        var existing = (await items.ListByUserIdAsync(request.UserId, ct) ?? [])
            .FirstOrDefault(i => i.BudgetProfileId == request.BudgetProfileId && i.Status != "disconnected" && i.InstitutionId == institutionId);
        if (existing is null) return;

        logger.LogWarning(
            "plaid.connect_rejected_institution_already_linked plaid_item_id={PlaidItemId} new_item_id={ItemId} institution_id={InstitutionId} user_id={UserId}",
            existing.Id, exchanged.ItemId, institutionId, request.UserId);
        try
        {
            await plaid.RemoveItemAsync(exchanged.AccessToken, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "plaid.remove_rejected_item_failed new_item_id={ItemId}", exchanged.ItemId);
        }
        throw new AppValidationException("This bank is already connected. Use Manage accounts on it to add more accounts.");
    }
}
