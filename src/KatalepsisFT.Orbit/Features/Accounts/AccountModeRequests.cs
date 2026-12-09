// Copied from Katalepsis Horizen.Ria/Features/Accounts/AccountModeRequests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Features.Accounts;

/// <summary>Paper and Testnet apply at once; Live opens a request that an Admin must approve.</summary>
public sealed record SetAccountModeCommand(int AccountId, ExecutionMode Mode) : IRequest<IRequestEvent>;

public sealed record ApproveLiveSwitchCommand(int AccountId, string? Comment) : IRequest<IRequestEvent>;

internal static class ModeSwitch
{
    public static async Task<string?> LiveBlockerAsync(RiaDbContext db, RiaAccount account, CancellationToken ct)
    {
        if (account.IsDemo)
        {
            return "Demo accounts can never go Live.";
        }

        RiaFirm? firm = await db.Firms.AsNoTracking().FirstOrDefaultAsync(f => f.Id == account.FirmId, ct);
        if (firm is null || firm.IsDemo)
        {
            return "Accounts of demo firms can never go Live.";
        }

        if (firm.Status != RiaFirmStatus.Active)
        {
            return "The firm must be Active before an account can go Live.";
        }

        if (account.Stage == RiaAccountStage.Closed)
        {
            return "The account is closed.";
        }

        if (!await WalletRules.HasActiveWalletAsync(db, account.Id, testnet: false, ct))
        {
            return "Live mode needs at least one linked wallet on a non-test venue.";
        }

        return null;
    }

    public static Task<bool> HasExecutingProposalAsync(RiaDbContext db, int accountId, CancellationToken ct) =>
        db.Proposals.AnyAsync(
            p => p.AccountId == accountId && (p.Status == ProposalStatus.Approved || p.Status == ProposalStatus.Executing),
            ct
        );

    /// <summary>Applies a mode change: open proposals of the old mode are cancelled, everything is audited.</summary>
    public static async Task ApplyAsync(RiaDbContext db, RiaAccount account, ExecutionMode mode, int userId, CancellationToken ct)
    {
        ExecutionMode from = account.Mode;
        List<RiaProposal> open = await db
            .Proposals.Where(p =>
                p.AccountId == account.Id && (p.Status == ProposalStatus.Draft || p.Status == ProposalStatus.PendingApproval)
            )
            .ToListAsync(ct);
        foreach (RiaProposal proposal in open)
        {
            proposal.Status = ProposalStatus.Cancelled;
            proposal.Revision++;
            proposal.Error = $"Cancelled: the account switched from {from} to {mode}.";
            RiaAudit.Add(db, "ProposalCancelled", AuditTypes.Proposal, proposal.Id, userId, new { reason = "ModeChanged", from, to = mode });
        }

        account.Mode = mode;
        account.UpdatedAt = DateTime.UtcNow;
        RiaAudit.Add(db, "ModeChanged", AuditTypes.Account, account.Id, userId, new { from, to = mode });
    }
}

internal sealed class SetAccountModeCommandHandler(RiaDbContext db, IUserAccessor user) : IRequestHandler<SetAccountModeCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(SetAccountModeCommand request, CancellationToken ct)
    {
        if (!Enum.IsDefined(request.Mode))
        {
            return new InvalidEvent("Unknown execution mode.");
        }

        RiaAccount? account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == request.AccountId, ct);
        if (account is null)
        {
            return new NotFoundEvent();
        }

        LiveSwitchState? pending = await LiveSwitchState.LoadPendingAsync(db, account.Id, ct);
        if (account.Mode == request.Mode)
        {
            if (pending is not null)
            {
                // Asking for the mode the account already has withdraws the pending Live request.
                RiaAudit.Add(db, AuditTypes.LiveSwitchCancelled, AuditTypes.Account, account.Id, user.UserId, new { reason = $"Withdrawn: stays in {account.Mode}" });
                await db.SaveChangesAsync(ct);
            }

            return new ContentEvent<ModeDto>(new ModeDto(account.Mode, null));
        }

        if (await ModeSwitch.HasExecutingProposalAsync(db, account.Id, ct))
        {
            return new ConflictEvent("A proposal of this account is approved or executing; wait for it or cancel it first.");
        }

        if (request.Mode == ExecutionMode.Live)
        {
            if (await ModeSwitch.LiveBlockerAsync(db, account, ct) is { } blocker)
            {
                return account.IsDemo ? new ForbidEvent(blocker) : new InvalidEvent(blocker);
            }

            if (pending is not null)
            {
                return new ContentEvent<ModeDto>(new ModeDto(account.Mode, pending.ToDto()));
            }

            RiaAuditEvent requested = RiaAudit.Add(
                db,
                AuditTypes.LiveSwitchRequested,
                AuditTypes.Account,
                account.Id,
                user.UserId,
                new { from = account.Mode, requestedBy = user.UserName }
            );
            await db.SaveChangesAsync(ct);
            return new ContentEvent<ModeDto>(
                new ModeDto(account.Mode, new PendingApprovalDto(0, ApprovalRules.LiveSwitchApprovals, user.UserId, requested.CreatedAt))
            );
        }

        if (request.Mode == ExecutionMode.Testnet && !await WalletRules.HasActiveWalletAsync(db, account.Id, testnet: true, ct))
        {
            return new InvalidEvent("Testnet mode needs at least one linked wallet on a testnet or demo venue.");
        }

        if (pending is not null)
        {
            RiaAudit.Add(db, AuditTypes.LiveSwitchCancelled, AuditTypes.Account, account.Id, user.UserId, new { reason = $"Switched to {request.Mode}" });
        }

        await ModeSwitch.ApplyAsync(db, account, request.Mode, user.UserId, ct);
        if (await RiaConcurrency.TrySaveAsync(db, ct) is { } conflict)
        {
            return conflict;
        }

        return new ContentEvent<ModeDto>(new ModeDto(account.Mode, null));
    }
}

internal sealed class ApproveLiveSwitchCommandHandler(RiaDbContext db, IUserAccessor user)
    : IRequestHandler<ApproveLiveSwitchCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(ApproveLiveSwitchCommand request, CancellationToken ct)
    {
        if (request.Comment?.Length > 1000)
        {
            return new InvalidEvent("Comment is too long (at most 1000 characters).");
        }

        RiaAccount? account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == request.AccountId, ct);
        if (account is null)
        {
            return new NotFoundEvent();
        }

        LiveSwitchState? pending = await LiveSwitchState.LoadPendingAsync(db, account.Id, ct);
        if (pending is null)
        {
            return new ConflictEvent("There is no pending Live switch for this account.");
        }

        if (!user.User.IsInRole(Roles.Admin))
        {
            return new ForbidEvent("Only Admins can approve a Live switch.");
        }

        if (pending.Approvals.Any(a => a.UserId == user.UserId))
        {
            return new ConflictEvent("You have already approved this Live switch.");
        }

        if (await ModeSwitch.LiveBlockerAsync(db, account, ct) is { } blocker)
        {
            return new InvalidEvent(blocker);
        }

        if (await ModeSwitch.HasExecutingProposalAsync(db, account.Id, ct))
        {
            return new ConflictEvent("A proposal of this account is approved or executing; wait for it or cancel it first.");
        }

        DateTime now = DateTime.UtcNow;
        var approval = new RiaApproval
        {
            Subject = ApprovalSubject.LiveModeSwitch,
            SubjectId = account.Id,
            UserId = user.UserId,
            UserName = user.UserName,
            Decision = ApprovalDecision.Approved,
            Comment = request.Comment,
            CreatedAt = now < pending.Request.CreatedAt ? pending.Request.CreatedAt : now,
        };
        db.Approvals.Add(approval);
        RiaAudit.Add(db, AuditTypes.LiveSwitchApproved, AuditTypes.Account, account.Id, user.UserId, new { request.Comment });

        int approvals = ApprovalRules.CountApprovals(pending.Approvals.Append(approval));
        PendingApprovalDto? stillPending = null;
        if (approvals >= ApprovalRules.LiveSwitchApprovals)
        {
            RiaAudit.Add(db, AuditTypes.LiveSwitchCompleted, AuditTypes.Account, account.Id, user.UserId, new { approvals });
            await ModeSwitch.ApplyAsync(db, account, ExecutionMode.Live, user.UserId, ct);
        }
        else
        {
            stillPending = new PendingApprovalDto(approvals, ApprovalRules.LiveSwitchApprovals, pending.RequestedByUserId, pending.Request.CreatedAt);
        }

        if (await RiaConcurrency.TrySaveAsync(db, ct) is { } conflict)
        {
            return conflict;
        }

        return new ContentEvent<ModeDto>(new ModeDto(account.Mode, stillPending));
    }
}
