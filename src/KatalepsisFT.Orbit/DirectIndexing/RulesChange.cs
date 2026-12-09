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

    public static bool Same(RiaAccountRestrictions a, RiaAccountRestrictions b) =>
        Tickers(a.ExcludedAssets).SetEquals(Tickers(b.ExcludedAssets))
        && a.MaxWeights.Count == b.MaxWeights.Count
        && a.MaxWeights.All(c => b.MaxWeights.Any(o => string.Equals(o.Key.Trim(), c.Key.Trim(), StringComparison.OrdinalIgnoreCase) && o.Value == c.Value));

    /// <summary>
    /// Null when the rules may change, with the account's waiting proposals marked cancelled in the context (the
    /// caller saves them together with the new rules, so an approval that lands in between fails the save).
    /// Otherwise why the change must wait.
    /// </summary>
    public static async Task<(string? Blocker, List<int> Cancelled)> PrepareAsync(RiaDbContext db, int accountId, int userId, CancellationToken cancellationToken)
    {
        if (await db.Proposals.AnyAsync(p => p.AccountId == accountId && (p.Status == ProposalStatus.Approved || p.Status == ProposalStatus.Executing), cancellationToken))
        {
            return (InFlight, []);
        }

        List<RiaProposal> open = await db.Proposals.Where(p => p.AccountId == accountId && (p.Status == ProposalStatus.Draft || p.Status == ProposalStatus.PendingApproval)).ToListAsync(cancellationToken);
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
