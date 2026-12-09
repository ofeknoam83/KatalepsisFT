using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.DirectIndexing;

/// <summary>
/// What a change of a client's rules (assets left out, largest weights) does to the proposals of the account.
/// Written here. A proposal is built under the rules of its moment: one that still waits for approval would trade
/// the old rules once approved, so it is cancelled; one that is approved or executing is already trading them, so
/// the change has to wait. Both ways of changing the rules use this: the direct-index card and the account form.
/// </summary>
internal static class RulesChange
{
    public const string InFlight = "A proposal of this account is approved or executing; wait for it or cancel it first.";
    public const string ChangedMeanwhile = "The account's rules were changed while this request ran; reload it and try again.";
    public const string ChangedSinceProposal = "The client's rules changed after this proposal was generated; generate a new one.";

    /// <summary>
    /// Takes the account's row until the open transaction ends, and says whether the account still has the rules the
    /// caller read (false: they changed meanwhile, and nothing is held). A change of the rules and an approval of one
    /// of the account's proposals both take it before they look at the other's work, so they run one after the other:
    /// the change sees the approval and waits for that proposal, or the approval sees the new rules and is refused.
    /// Without it an approval could commit between the change's read of the proposals and its save. It is an update
    /// that changes nothing, so it holds on any database; on Postgres a second taker waits for the first to finish
    /// and then compares the rules as they are by then.
    /// </summary>
    public static async Task<bool> LockAsync(RiaDbContext db, int accountId, string rulesAsRead, CancellationToken cancellationToken) =>
        await db.Accounts.Where(a => a.Id == accountId && a.RestrictionsJson == rulesAsRead).ExecuteUpdateAsync(s => s.SetProperty(a => a.UpdatedAt, a => a.UpdatedAt), cancellationToken) == 1;

    public static bool Same(RiaAccountRestrictions a, RiaAccountRestrictions b) =>
        Tickers(a.ExcludedAssets).SetEquals(Tickers(b.ExcludedAssets))
        && a.MaxWeights.Count == b.MaxWeights.Count
        && a.MaxWeights.All(c => b.MaxWeights.Any(o => string.Equals(o.Key.Trim(), c.Key.Trim(), StringComparison.OrdinalIgnoreCase) && o.Value == c.Value));

    /// <summary>
    /// Null when the rules may change, with the account's waiting proposals marked cancelled in the context (the
    /// caller saves them together with the new rules, so a rejection or an edit that lands in between fails the save).
    /// Otherwise why the change must wait. The caller holds <see cref="LockAsync"/> in a transaction that also saves
    /// the new rules, so no approval can commit between this read and that save.
    /// </summary>
    public static async Task<(string? Blocker, List<int> Cancelled)> PrepareAsync(RiaDbContext db, int accountId, int userId, CancellationToken cancellationToken)
    {
        // One read of every proposal that is still alive, all of them tracked, made while the account is locked: an
        // approval that came first is seen as in flight here, and one that comes later waits and then finds the new
        // rules. A proposal still being built under the old rules is inserted with their stamp and refused at approval.
        List<RiaProposal> alive = await db
            .Proposals.Where(p =>
                p.AccountId == accountId
                && (p.Status == ProposalStatus.Draft || p.Status == ProposalStatus.PendingApproval || p.Status == ProposalStatus.Approved || p.Status == ProposalStatus.Executing)
            )
            .ToListAsync(cancellationToken);
        if (alive.Any(p => p.Status is ProposalStatus.Approved or ProposalStatus.Executing))
        {
            return (InFlight, []);
        }

        List<RiaProposal> open = alive;
        foreach (RiaProposal proposal in open)
        {
            proposal.Status = ProposalStatus.Cancelled;
            proposal.Revision++;
            proposal.Error = "Cancelled: the client's rules changed.";
            RiaAudit.Add(db, "ProposalCancelled", AuditTypes.Proposal, proposal.Id, userId, new { reason = "RulesChanged" });
        }

        return (null, open.Select(p => p.Id).ToList());
    }

    private static HashSet<string> Tickers(IEnumerable<string> assets) => assets.Select(a => a.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
}
