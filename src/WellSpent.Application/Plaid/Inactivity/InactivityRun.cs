using Microsoft.Extensions.Logging;
using WellSpent.Application.Notifications;
using WellSpent.Domain.Abstractions;

namespace WellSpent.Application.Plaid.Inactivity;

public sealed record InactivityRunReport(int Notices, int Resets, int Disconnects, int DisconnectFailures, int Skipped);

/// <summary>
/// The daily inactivity pass over every live bank link (#141). Mode "off" does nothing, "dry-run" only logs what it
/// would do, "on" sends notices and disconnects (at most <see cref="MaxDisconnectsPerRun"/> a run). Every decision is
/// logged with the item, budget, owner and the activity it was based on.
/// </summary>
public sealed class InactivityRun(IPlaidItemRepository items, PlaidItemRemoval removal, NotificationDispatcher notifications, ILogger<InactivityRun> logger)
{
    public const int MaxDisconnectsPerRun = 10;
    public const string Off = "off", DryRun = "dry-run", On = "on";

    public async Task<InactivityRunReport> RunAsync(string? mode, DateTimeOffset now, CancellationToken ct)
    {
        mode = mode is DryRun or On ? mode : Off;
        if (mode == Off)
        {
            logger.LogInformation("plaid.inactivity.off");
            return new InactivityRunReport(0, 0, 0, 0, 0);
        }
        var live = mode == On;
        int notices = 0, resets = 0, disconnects = 0, failures = 0, skipped = 0;

        foreach (var (item, owner) in await items.ListForInactivityCheckAsync(ct) ?? [])
        {
            var step = InactivityRules.Next(owner.LastActiveAt, item.InactivityNoticeStage, item.InactivityNoticeAt, now);
            if (step == InactivityStep.None) continue;
            logger.LogInformation(
                "plaid.inactivity.step mode={Mode} step={Step} plaid_item_id={PlaidItemId} budget_id={BudgetId} owner_id={OwnerId} last_active_at={LastActiveAt} notice_stage={Stage}",
                mode, step, item.Id, item.BudgetProfileId, owner.Id, owner.LastActiveAt, item.InactivityNoticeStage);
            try
            {
                if (step == InactivityStep.Reset)
                {
                    if (live) await items.SetInactivityNoticeAsync(item.Id, 0, null, ct);
                    resets++;
                    continue;
                }
                if (!owner.IsVerified)
                {
                    // No notice can reach them, so nothing is done to their link either.
                    logger.LogWarning("plaid.inactivity.skipped_unverified mode={Mode} plaid_item_id={PlaidItemId} owner_id={OwnerId}", mode, item.Id, owner.Id);
                    skipped++;
                    continue;
                }
                if (step == InactivityStep.Disconnect)
                {
                    if (disconnects >= MaxDisconnectsPerRun)
                    {
                        logger.LogWarning("plaid.inactivity.cap_reached mode={Mode} plaid_item_id={PlaidItemId} cap={Cap}", mode, item.Id, MaxDisconnectsPerRun);
                        skipped++;
                        continue;
                    }
                    if (live)
                    {
                        if (!await removal.RemoveAsync(item, ct))
                        {
                            logger.LogError("plaid.inactivity.disconnect_failed plaid_item_id={PlaidItemId} owner_id={OwnerId}: kept live, retried next run", item.Id, owner.Id);
                            failures++;
                            continue;
                        }
                        await items.MarkDisconnectedAsync(item.Id, "inactivity", now, ct);
                        await notifications.HandleInactivityDisconnectAsync(owner, item, ct);
                    }
                    disconnects++;
                    continue;
                }

                var stage = step switch { InactivityStep.Notice1 => 1, InactivityStep.Notice2 => 2, _ => 3 };
                if (live)
                {
                    var idleDays = (int)(now - owner.LastActiveAt!.Value).TotalDays;
                    var daysLeft = Math.Max(InactivityRules.DisconnectDays - idleDays, InactivityRules.MinGapDays * (4 - stage));
                    await notifications.HandleInactivityNoticeAsync(owner, item, stage, daysLeft, ct);
                    await items.SetInactivityNoticeAsync(item.Id, stage, now, ct);
                }
                notices++;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "plaid.inactivity.item_failed mode={Mode} step={Step} plaid_item_id={PlaidItemId} owner_id={OwnerId}", mode, step, item.Id, owner.Id);
                failures++;
            }
        }

        logger.LogInformation("plaid.inactivity.done mode={Mode} notices={Notices} resets={Resets} disconnects={Disconnects} failures={Failures} skipped={Skipped}",
            mode, notices, resets, disconnects, failures, skipped);
        return new InactivityRunReport(notices, resets, disconnects, failures, skipped);
    }
}
