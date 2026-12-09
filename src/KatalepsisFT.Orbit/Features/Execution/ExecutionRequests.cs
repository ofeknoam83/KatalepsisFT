// Copied from Katalepsis Horizen.Ria/Features/Execution/ExecutionRequests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Execution.Worker;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Features.Execution;

public sealed record HaltAccountCommand(int AccountId, string? Reason) : IRequest<IRequestEvent>;

public sealed record ResumeAccountCommand(int AccountId, string? Reason) : IRequest<IRequestEvent>;

public sealed record GetExecutionStatusQuery : IRequest<IRequestEvent>;

public sealed record HaltModuleCommand(string? Reason) : IRequest<IRequestEvent>;

/// <summary>Releasing a module halt needs an Admin other than the one who halted.</summary>
public sealed record ReleaseHaltCommand(int HaltId) : IRequest<IRequestEvent>;

internal static class ExecutionStatusReader
{
    public static async Task<ExecutionStatusDto> ReadAsync(RiaDbContext db, CancellationToken ct)
    {
        RiaHalt? moduleHalt = await db
            .Halts.AsNoTracking()
            .Where(h => h.Scope == HaltScope.Module && h.ReleasedAt == null)
            .OrderByDescending(h => h.Id)
            .FirstOrDefaultAsync(ct);
        int activeProposals = await db.Proposals.CountAsync(
            p => p.Status == ProposalStatus.Approved || p.Status == ProposalStatus.Executing,
            ct
        );
        int openOrders = await db.Orders.CountAsync(
            o => o.Status == RiaOrderStatus.Pending || o.Status == RiaOrderStatus.Working || o.Status == RiaOrderStatus.PartiallyFilled,
            ct
        );
        List<HaltedAccountDto> haltedAccounts = await HaltedAccountsAsync(db, ct);
        RiaWorkerHeartbeat? heartbeat = await db
            .WorkerHeartbeats.AsNoTracking()
            .Where(h => h.Worker == WorkerHeartbeats.Executor)
            .FirstOrDefaultAsync(ct);
        return new ExecutionStatusDto(
            moduleHalt is not null,
            moduleHalt?.Id,
            moduleHalt?.Reason,
            activeProposals,
            openOrders,
            haltedAccounts.Count,
            heartbeat?.LastSeenAt,
            WorkerHeartbeats.IsOnline(heartbeat?.LastSeenAt, DateTime.UtcNow),
            haltedAccounts,
            heartbeat is null ? null : new WorkerStatusDto(heartbeat.Instance, heartbeat.Version, heartbeat.StartedAt, heartbeat.LastSeenAt)
        );
    }

    /// <summary>Accounts halted by an open halt row or by the account flag, each once; the newest open row wins.</summary>
    private static async Task<List<HaltedAccountDto>> HaltedAccountsAsync(RiaDbContext db, CancellationToken ct)
    {
        List<RiaHalt> openRows = await db
            .Halts.AsNoTracking()
            .Where(h => h.Scope == HaltScope.Account && h.ReleasedAt == null && h.AccountId != null)
            .OrderByDescending(h => h.Id)
            .ToListAsync(ct);
        Dictionary<int, RiaHalt> rowByAccount = openRows.GroupBy(h => h.AccountId!.Value).ToDictionary(g => g.Key, g => g.First());
        List<int> ids = rowByAccount.Keys.ToList();
        var accounts = await db
            .Accounts.AsNoTracking()
            .Where(a => a.IsHalted || ids.Contains(a.Id))
            .OrderBy(a => a.Name)
            .Select(a => new { a.Id, a.Name, FirmName = a.Firm != null ? a.Firm.Name : string.Empty, a.HaltReason })
            .ToListAsync(ct);
        return accounts
            .Select(a =>
            {
                RiaHalt? row = rowByAccount.GetValueOrDefault(a.Id);
                return new HaltedAccountDto(
                    a.Id,
                    a.Name,
                    a.FirmName,
                    row?.Reason ?? a.HaltReason,
                    row?.CreatedByUserId,
                    row?.CreatedAt,
                    row?.Id
                );
            })
            .ToList();
    }

    public static string? ValidateReason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? "A reason is required."
        : reason.Length > 1000 ? "The reason is too long (at most 1000 characters)."
        : null;
}

internal sealed class HaltAccountCommandHandler(RiaDbContext db, RiaReadModel read, IExecutionControl control, IUserAccessor user)
    : IRequestHandler<HaltAccountCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(HaltAccountCommand request, CancellationToken ct)
    {
        if (ExecutionStatusReader.ValidateReason(request.Reason) is { } error)
        {
            return new InvalidEvent(error);
        }

        RiaAccount? account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == request.AccountId, ct);
        if (account is null)
        {
            return new NotFoundEvent();
        }

        bool halted =
            account.IsHalted
            || await db.Halts.AnyAsync(h => h.Scope == HaltScope.Account && h.AccountId == account.Id && h.ReleasedAt == null, ct);
        if (halted)
        {
            return new ConflictEvent("The account is already halted.");
        }

        // The execution control writes the "AccountHalted" audit row itself.
        await control.HaltAsync(HaltScope.Account, account.Id, request.Reason!.Trim(), user.UserId, ct);
        return new ContentEvent<AccountDetail>((await read.AccountDetailAsync(account.Id, ct))!);
    }
}

internal sealed class ResumeAccountCommandHandler(RiaDbContext db, RiaReadModel read, IExecutionControl control, IUserAccessor user)
    : IRequestHandler<ResumeAccountCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(ResumeAccountCommand request, CancellationToken ct)
    {
        if (request.Reason?.Length > 1000)
        {
            return new InvalidEvent("The reason is too long (at most 1000 characters).");
        }

        RiaAccount? account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == request.AccountId, ct);
        if (account is null)
        {
            return new NotFoundEvent();
        }

        List<RiaHalt> halts = await db
            .Halts.AsNoTracking()
            .Where(h => h.Scope == HaltScope.Account && h.AccountId == account.Id && h.ReleasedAt == null)
            .ToListAsync(ct);
        if (halts.Count == 0 && !account.IsHalted)
        {
            return new ConflictEvent("The account is not halted.");
        }

        if (halts.Any(h => h.CreatedByUserId == user.UserId))
        {
            return new ForbidEvent("An account halt must be released by a user other than the one who halted it.");
        }

        foreach (RiaHalt halt in halts)
        {
            await control.ReleaseAsync(halt.Id, user.UserId, ct);
        }

        if (halts.Count == 0)
        {
            // Flag set without a halt row (nothing for the execution control to release): clear it here.
            account.IsHalted = false;
            account.HaltReason = null;
        }

        RiaAudit.Add(db, "AccountResumed", AuditTypes.Account, account.Id, user.UserId, new { reason = request.Reason, halts = halts.Select(h => h.Id).ToList() });
        await db.SaveChangesAsync(ct);
        return new ContentEvent<AccountDetail>((await read.AccountDetailAsync(account.Id, ct))!);
    }
}

internal sealed class GetExecutionStatusQueryHandler(RiaDbContext db) : IRequestHandler<GetExecutionStatusQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetExecutionStatusQuery request, CancellationToken ct) =>
        new ContentEvent<ExecutionStatusDto>(await ExecutionStatusReader.ReadAsync(db, ct));
}

internal sealed class HaltModuleCommandHandler(RiaDbContext db, IExecutionControl control, IUserAccessor user)
    : IRequestHandler<HaltModuleCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(HaltModuleCommand request, CancellationToken ct)
    {
        if (ExecutionStatusReader.ValidateReason(request.Reason) is { } error)
        {
            return new InvalidEvent(error);
        }

        if (await db.Halts.AnyAsync(h => h.Scope == HaltScope.Module && h.ReleasedAt == null, ct))
        {
            return new ConflictEvent("The module is already halted.");
        }

        // The execution control writes the "ModuleHalted" audit row itself.
        await control.HaltAsync(HaltScope.Module, null, request.Reason!.Trim(), user.UserId, ct);
        return new ContentEvent<ExecutionStatusDto>(await ExecutionStatusReader.ReadAsync(db, ct));
    }
}

internal sealed class ReleaseHaltCommandHandler(RiaDbContext db, IExecutionControl control, IUserAccessor user)
    : IRequestHandler<ReleaseHaltCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(ReleaseHaltCommand request, CancellationToken ct)
    {
        RiaHalt? halt = await db.Halts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == request.HaltId, ct);
        if (halt is null)
        {
            return new NotFoundEvent();
        }

        if (halt.ReleasedAt is not null)
        {
            return new ConflictEvent("The halt is already released.");
        }

        if (halt.Scope == HaltScope.Module)
        {
            if (!user.User.IsInRole(Roles.Admin))
            {
                return new ForbidEvent("Only Admins can release a module halt.");
            }

            if (halt.CreatedByUserId == user.UserId)
            {
                return new ForbidEvent("A module halt must be released by an Admin other than the one who halted.");
            }
        }

        if (halt.CreatedByUserId == user.UserId)
        {
            return new ForbidEvent("A halt must be released by a user other than the one who halted it.");
        }

        await control.ReleaseAsync(halt.Id, user.UserId, ct);
        RiaAudit.Add(db, "HaltReleased", AuditTypes.Halt, halt.Id, user.UserId, new { halt.Scope, halt.AccountId });
        await db.SaveChangesAsync(ct);
        return new ContentEvent<ExecutionStatusDto>(await ExecutionStatusReader.ReadAsync(db, ct));
    }
}
