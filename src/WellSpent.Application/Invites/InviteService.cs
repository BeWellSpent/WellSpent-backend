using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WellSpent.Application.Abstractions;
using WellSpent.Application.Common;
using WellSpent.Application.Configuration;
using WellSpent.Application.Users;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.Invites;

public sealed class InviteService(
    IInviteRepository invites,
    IBudgetProfileRepository profiles,
    IUserRepository users,
    ILogger<InviteService> logger,
    BudgetAccessGuard access,
    IEmailSender emailSender,
    IOptions<AuthOptions> options)
{
    /// <summary>Links the authenticated user to the budget. If the invitee has no account they must register first (handled client-side — this RPC always requires a bearer token).</summary>
    public async Task<Guid> AcceptBudgetInvite(Guid callerId, Guid token, CancellationToken ct)
    {
        var invite = await InviteLookup.GetValidAsync(invites, logger, token, ct);

        // Verify the caller's account still exists — JWT is stateless so the
        // auth middleware doesn't catch a deleted user, and the FK on
        // user_id would otherwise surface as a raw DB error.
        await users.GetByIdAsync(callerId, ct);

        var already = await profiles.ExistsPersonForUserAsync(invite.BudgetProfileId, callerId, ct);
        if (already)
        {
            // Idempotent: mark accepted (best-effort) and return the budget
            // id so the frontend can redirect either way.
            await TryMarkAcceptedAsync(invite.Id, ct);
            return invite.BudgetProfileId;
        }

        if (invite.BudgetPersonId is { } personId)
        {
            // Safe: the column is BIGINT but always holds a value that came
            // from a 32-bit SERIAL PK (see BudgetInvite.BudgetPersonId).
            await profiles.LinkPersonToUserAsync((int)personId, callerId, invite.Role, ct);
        }
        else
        {
            var caller = await users.GetByIdAsync(callerId, ct);
            await profiles.AddPersonAsync(new BudgetPerson
            {
                BudgetProfileId = invite.BudgetProfileId,
                UserName = UserDisplayRules.DisplayName(caller),
                UserId = callerId,
                Color = "",
                Role = invite.Role,
            }, ct);
        }

        await TryMarkAcceptedAsync(invite.Id, ct);
        return invite.BudgetProfileId;
    }

    public async Task CancelBudgetInvite(Guid callerId, Guid inviteId, CancellationToken ct)
    {
        var invite = await invites.GetByIdAsync(inviteId, ct);
        await access.EnsureAdminAsync(invite.BudgetProfileId, callerId, ct);

        if (invite.Status != "pending")
        {
            throw new AppValidationException("only pending invites can be cancelled");
        }

        await invites.UpdateStatusAsync(inviteId, "cancelled", ct);
    }

    /// <summary>Public — no auth required. Drives the invite preview page shown before the user authenticates.</summary>
    public async Task<BudgetInviteDto> GetBudgetInvite(Guid token, CancellationToken ct)
    {
        var invite = await InviteLookup.GetValidAsync(invites, logger, token, ct);

        var profile = await profiles.GetByIdAsync(invite.BudgetProfileId, ct);
        var inviter = await users.GetByIdAsync(invite.InvitedBy, ct);
        return InviteDisplay.ToDto(invite, profile.Name, InviteDisplay.InviterName(inviter));
    }

    public async Task<List<BudgetInviteDto>> ListBudgetInvites(Guid callerId, Guid budgetProfileId, CancellationToken ct)
    {
        await access.EnsureAdminAsync(budgetProfileId, callerId, ct);
        var rows = await invites.ListByProfileAsync(budgetProfileId, ct);

        // budgetName/inviterName are deliberately empty — mirrors Go's
        // handler exactly (toProtoInvite(inv, "", "")). The caller is
        // managing invites for a budget they're already on.
        return rows.Select(r => InviteDisplay.ToDto(r, "", "")).ToList();
    }

    /// <summary>BudgetPersonId null/0 means "create a new BudgetPerson on acceptance" rather than linking an existing placeholder.</summary>
    public async Task<BudgetInviteDto> SendBudgetInvite(Guid callerId, Guid budgetProfileId, string rawEmail, string role, int? budgetPersonId, CancellationToken ct)
    {
        // Roles offered are collaborator and viewer, never admin — matching
        // the setup flow's own invite panels (an admin can remove whoever
        // invited them, which isn't a dropdown decision mid-setup).
        if (role is not ("collaborator" or "viewer"))
        {
            throw new AppValidationException("role must be collaborator or viewer");
        }

        var profile = await access.EnsureAdminAsync(budgetProfileId, callerId, ct);

        // If a person is linked, verify they belong to this budget.
        long? personId = null;
        if (budgetPersonId is { } pid && pid != 0)
        {
            await profiles.GetPersonAsync(pid, budgetProfileId, ct);
            personId = pid;
        }

        var email = rawEmail.Trim().ToLowerInvariant();
        var invite = await invites.CreateAsync(new BudgetInvite
        {
            BudgetProfileId = budgetProfileId,
            Email = email,
            Role = role,
            InvitedBy = callerId,
            BudgetPersonId = personId,
            Status = "pending",
            ExpiresAt = DateTime.UtcNow.Add(InviteDisplay.Ttl),
        }, ct);

        // Best-effort — the invite is already persisted; a failed send just
        // means the recipient never got the email (no automatic resend path
        // on this RPC, same as Go).
        try
        {
            var link = $"{options.Value.FrontendUrl.TrimEnd('/')}/en/invite/{invite.Token}";
            var html = $"""
                <p>You've been invited to collaborate on the <strong>{profile.Name}</strong> budget in WellSpent.</p>
                <p><a href="{link}" style="display:inline-block;padding:10px 20px;background:#1976d2;color:#fff;text-decoration:none;border-radius:4px;">Accept invitation</a></p>
                <p>If the button above doesn't work, copy and paste this link into your browser:</p>
                <p>{link}</p>
                <p>This link expires in 7 days.</p>
                """;
            await emailSender.SendAsync(email, $"You're invited to the {profile.Name} budget", html, ct);
            logger.LogInformation("invite.email.sent to={To}", email);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "invite.email.failed to={To}", email);
        }

        // budgetName/inviterName are deliberately empty here — mirrors Go's
        // handler exactly (toProtoInvite(inv, "", "")). Only GetBudgetInvite,
        // the public preview page, populates them; the caller here already
        // knows their own budget's name.
        return InviteDisplay.ToDto(invite, "", "");
    }

    

    // The invite stays pending and can be redeemed a second time if this fails.
    private async Task TryMarkAcceptedAsync(Guid inviteId, CancellationToken ct)
    {
        try
        {
            await invites.UpdateStatusAsync(inviteId, "accepted", ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "invite.mark_accepted_failed id={InviteId}", inviteId);
        }
    }
}
