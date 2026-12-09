// Copied from Katalepsis Horizen.Ria/Features/Common/LiveSwitchState.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Features.Common;

/// <summary>
/// A pending "switch to Live" request, waiting for one Admin approval. The domain has no request entity, so the request lives in the audit trail
/// (<see cref="AuditTypes.LiveSwitchRequested"/> on the account; closed by Completed or Cancelled) and its approvals are
/// <see cref="ApprovalSubject.LiveModeSwitch"/> rows for the account created after the request.
/// </summary>
public sealed class LiveSwitchState
{
    public required RiaAuditEvent Request { get; init; }
    public required IReadOnlyList<RiaApproval> Approvals { get; init; }

    public int RequestedByUserId => Request.UserId;

    /// <summary>Distinct approving users.</summary>
    public int ApprovalCount => ApprovalRules.CountApprovals(Approvals);

    public PendingApprovalDto ToDto() =>
        new(ApprovalCount, ApprovalRules.LiveSwitchApprovals, RequestedByUserId, Request.CreatedAt);

    /// <summary>Ids of the accounts (among <paramref name="accountIds"/>) whose latest Live-switch lifecycle event is a request.</summary>
    public static async Task<HashSet<int>> PendingAccountIdsAsync(RiaDbContext db, IReadOnlyCollection<int> accountIds, CancellationToken ct)
    {
        string[] lifecycle = [AuditTypes.LiveSwitchRequested, AuditTypes.LiveSwitchCompleted, AuditTypes.LiveSwitchCancelled];
        var events = await db
            .AuditEvents.AsNoTracking()
            .Where(e => e.SubjectType == AuditTypes.Account && accountIds.Contains(e.SubjectId) && lifecycle.Contains(e.Type))
            .Select(e => new { e.SubjectId, e.Id, e.Type })
            .ToListAsync(ct);
        return events
            .GroupBy(e => e.SubjectId)
            .Where(g => g.OrderByDescending(e => e.Id).First().Type == AuditTypes.LiveSwitchRequested)
            .Select(g => g.Key)
            .ToHashSet();
    }

    public static async Task<LiveSwitchState?> LoadPendingAsync(RiaDbContext db, int accountId, CancellationToken ct)
    {
        string[] lifecycle = [AuditTypes.LiveSwitchRequested, AuditTypes.LiveSwitchCompleted, AuditTypes.LiveSwitchCancelled];
        RiaAuditEvent? last = await db
            .AuditEvents.AsNoTracking()
            .Where(e => e.SubjectType == AuditTypes.Account && e.SubjectId == accountId && lifecycle.Contains(e.Type))
            .OrderByDescending(e => e.Id)
            .FirstOrDefaultAsync(ct);
        if (last is null || last.Type != AuditTypes.LiveSwitchRequested)
        {
            return null;
        }

        List<RiaApproval> approvals = await db
            .Approvals.AsNoTracking()
            .Where(a => a.Subject == ApprovalSubject.LiveModeSwitch && a.SubjectId == accountId && a.CreatedAt >= last.CreatedAt)
            .OrderBy(a => a.CreatedAt)
            .ToListAsync(ct);
        return new LiveSwitchState { Request = last, Approvals = approvals };
    }
}
