// Copied from Katalepsis Horizen.Ria/Features/Common/AccountDeletion.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Features.Common;

/// <summary>
/// Hard delete of SMAs with every dependent row: proposals with their orders and fills, approvals, paper holdings, position
/// snapshots, account halts, subscriptions and wallet links. Audit rows are never deleted here, so the trail of a deleted account
/// survives. Callers run <see cref="BlockerAsync"/> and <see cref="DeleteAccountsAsync"/> inside one transaction.
/// </summary>
public static class AccountDeletion
{
    private static readonly RiaOrderStatus[] OpenOrderStatuses = [RiaOrderStatus.Pending, RiaOrderStatus.Working, RiaOrderStatus.PartiallyFilled];

    /// <summary>
    /// Null when the accounts may be deleted; otherwise why not: a proposal is approved or executing, or a child order is still
    /// open on the venue (also when its proposal already ended Failed or PartiallyCompleted because a cancel was not confirmed).
    /// On Postgres the accounts' proposal rows are locked first (SELECT … FOR UPDATE), so an approval or the executor's claim that
    /// races the deletion waits for the transaction and then updates nothing; the eligibility check runs while the lock is held.
    /// </summary>
    public static async Task<string?> BlockerAsync(RiaDbContext db, IReadOnlyCollection<int> accountIds, CancellationToken ct)
    {
        if (accountIds.Count == 0)
        {
            return null;
        }

        if (db.Database.IsNpgsql())
        {
            int[] ids = accountIds.ToArray();
            // Added here: the account rows first, the order in which an approval and a change of rules take them
            // (DirectIndexing/RulesChange.LockAsync), so a deletion cannot deadlock with either.
            await db.Database.ExecuteSqlAsync($"SELECT id FROM orbit_accounts WHERE id = ANY({ids}) ORDER BY id FOR UPDATE", ct);
            await db.Database.ExecuteSqlAsync($"SELECT id FROM orbit_proposals WHERE account_id = ANY({ids}) FOR UPDATE", ct);
        }

        bool inFlight = await db.Proposals.AnyAsync(
            p => accountIds.Contains(p.AccountId) && (p.Status == ProposalStatus.Approved || p.Status == ProposalStatus.Executing),
            ct
        );
        if (inFlight)
        {
            return "A proposal of this account is approved or executing; wait for it to finish or cancel it first.";
        }

        bool openOrder = await db.Orders.AnyAsync(
            o => accountIds.Contains(o.ProposalOrder!.Proposal!.AccountId) && OpenOrderStatuses.Contains(o.Status),
            ct
        );
        return openOrder ? "An order of this account is still open on the venue (or its cancellation was not confirmed); reconcile it first." : null;
    }

    public static async Task DeleteAccountsAsync(RiaDbContext db, IReadOnlyCollection<int> accountIds, CancellationToken ct)
    {
        List<int> proposalIds = await db.Proposals.Where(p => accountIds.Contains(p.AccountId)).Select(p => p.Id).ToListAsync(ct);
        List<int> parentOrderIds = await db.ProposalOrders.Where(o => proposalIds.Contains(o.ProposalId)).Select(o => o.Id).ToListAsync(ct);
        List<int> childOrderIds = await db.Orders.Where(o => parentOrderIds.Contains(o.ProposalOrderId)).Select(o => o.Id).ToListAsync(ct);

        await db.Fills.Where(x => childOrderIds.Contains(x.OrderId)).ExecuteDeleteAsync(ct);
        await db.Orders.Where(x => childOrderIds.Contains(x.Id)).ExecuteDeleteAsync(ct);
        await db.ProposalOrders.Where(x => parentOrderIds.Contains(x.Id)).ExecuteDeleteAsync(ct);
        await db
            .Approvals.Where(x =>
                (x.Subject == ApprovalSubject.Proposal && proposalIds.Contains(x.SubjectId))
                || (x.Subject == ApprovalSubject.LiveModeSwitch && accountIds.Contains(x.SubjectId))
            )
            .ExecuteDeleteAsync(ct);
        await db.Proposals.Where(x => proposalIds.Contains(x.Id)).ExecuteDeleteAsync(ct);
        // Added here: the account's tax lots, realised gains and tax settings go with it.
        await db.RealisedGains.Where(x => accountIds.Contains(x.AccountId)).ExecuteDeleteAsync(ct);
        await db.TaxLots.Where(x => accountIds.Contains(x.AccountId)).ExecuteDeleteAsync(ct);
        await db.TaxProfiles.Where(x => accountIds.Contains(x.AccountId)).ExecuteDeleteAsync(ct);
        await db.PositionSnapshots.Where(x => accountIds.Contains(x.AccountId)).ExecuteDeleteAsync(ct);
        await db.PaperHoldings.Where(x => accountIds.Contains(x.AccountId)).ExecuteDeleteAsync(ct);
        await db.Halts.Where(x => x.AccountId != null && accountIds.Contains(x.AccountId.Value)).ExecuteDeleteAsync(ct);
        await db.Subscriptions.Where(x => accountIds.Contains(x.AccountId)).ExecuteDeleteAsync(ct);
        await db.AccountWallets.Where(x => accountIds.Contains(x.AccountId)).ExecuteDeleteAsync(ct);
        await db.Accounts.Where(x => accountIds.Contains(x.Id)).ExecuteDeleteAsync(ct);
    }
}
