using System.Net;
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

        // Also proves the account still exists — JWT is stateless, so a deleted user would otherwise hit the FK on user_id.
        var caller = await users.GetByIdAsync(callerId, ct);

        // Possessing the token is not enough: it must be redeemed by the address it was sent to (#157).
        if (!UserDisplayRules.IsVerificationSatisfied(caller)
            || !string.Equals(caller.Email.Trim(), invite.Email, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("invite.accept.rejected reason=email_mismatch_or_unverified invite_id={InviteId} budget_id={BudgetId} user_id={UserId}", invite.Id, invite.BudgetProfileId, callerId);
            throw new ForbiddenException("this invitation was sent to a different email address");
        }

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
            var placeholder = await profiles.GetPersonAsync((int)personId, invite.BudgetProfileId, ct);
            if (placeholder.UserId is not null)
            {
                logger.LogWarning("invite.accept.rejected reason=person_already_linked invite_id={InviteId} person_id={PersonId} user_id={UserId}", invite.Id, personId, callerId);
                throw new AppValidationException("this invitation can no longer be accepted");
            }
            await profiles.LinkPersonToUserAsync((int)personId, callerId, invite.Role, ct);
        }
        else
        {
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

        var email = EmailValidator.NormalizeAndValidate(rawEmail);
        var profile = await access.EnsureAdminAsync(budgetProfileId, callerId, ct);

        // Sending mail from our domain to any address needs a proven inbox, enforced here and not only in the clients.
        var caller = await users.GetByIdAsync(callerId, ct);
        if (!UserDisplayRules.IsVerificationSatisfied(caller))
        {
            logger.LogWarning("invite.send.rejected reason=unverified user_id={UserId} budget_id={BudgetId}", callerId, budgetProfileId);
            throw new ForbiddenException("verify your email before inviting people");
        }

        await EnsureUnderDailyCapAsync(callerId, budgetProfileId, ct);

        // If a person is linked, verify they belong to this budget.
        long? personId = null;
        if (budgetPersonId is { } pid && pid != 0)
        {
            var person = await profiles.GetPersonAsync(pid, budgetProfileId, ct);
            if (person.UserId is not null)
            {
                throw new AppValidationException("that person already has an account on this budget");
            }
            personId = pid;
        }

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
            // The budget name is user-typed: encoded in the body, and kept out of the subject.
            var html = $"""
                <p>You've been invited to collaborate on the <strong>{WebUtility.HtmlEncode(profile.Name)}</strong> budget in WellSpent.</p>
                <p><a href="{link}" style="display:inline-block;padding:10px 20px;background:#1976d2;color:#fff;text-decoration:none;border-radius:4px;">Accept invitation</a></p>
                <p>If the button above doesn't work, copy and paste this link into your browser:</p>
                <p>{link}</p>
                <p>This link expires in 7 days.</p>
                """;
            await emailSender.SendAsync(email, "You've been invited to a budget on WellSpent", html, ct);
            logger.LogInformation("invite.email.sent invite_id={InviteId} budget_id={BudgetId} user_id={UserId} to={To}", invite.Id, budgetProfileId, callerId, LogMask.Email(email));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "invite.email.failed invite_id={InviteId} budget_id={BudgetId} user_id={UserId} to={To}", invite.Id, budgetProfileId, callerId, LogMask.Email(email));
        }

        // budgetName/inviterName are deliberately empty here — mirrors Go's
        // handler exactly (toProtoInvite(inv, "", "")). Only GetBudgetInvite,
        // the public preview page, populates them; the caller here already
        // knows their own budget's name.
        return InviteDisplay.ToDto(invite, "", "");
    }

    private async Task EnsureUnderDailyCapAsync(Guid callerId, Guid budgetProfileId, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-1);
        var byUser = await invites.CountByInviterSinceAsync(callerId, since, ct);
        var byBudget = await invites.CountByProfileSinceAsync(budgetProfileId, since, ct);
        if (byUser >= InviteDisplay.MaxInvitesPerUserPerDay || byBudget >= InviteDisplay.MaxInvitesPerBudgetPerDay)
        {
            logger.LogWarning("invite.send.rate_limited user_id={UserId} budget_id={BudgetId} by_user={ByUser} by_budget={ByBudget}", callerId, budgetProfileId, byUser, byBudget);
            throw new TooManyRequestsException("too many invitations sent today, try again later", TimeSpan.FromHours(1));
        }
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
