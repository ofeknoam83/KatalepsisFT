// Copied from Katalepsis Horizen.Ria/Execution/ExecutionControl.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>
/// Module and account halts (RiaHalts). A halt only writes rows: the executor in RiaExecutionWorker checks
/// <see cref="IsHaltedAsync"/> before every child order and while an order works, cancels the module's open
/// orders and marks the proposal Halted. Releasing needs a different user than the one who halted (maker ≠ checker);
/// role checks (Admin/Trader) are done by the API.
/// </summary>
public sealed class ExecutionControl(RiaDbContext db, TimeProvider time, ILogger<ExecutionControl> logger) : IExecutionControl
{
    private const int MaxReasonLength = 1000;

    public async Task HaltAsync(HaltScope scope, int? accountId, string reason, int userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("A halt needs a reason.", nameof(reason));
        }

        string text = reason.Trim();
        text = text.Length > MaxReasonLength ? text[..MaxReasonLength] : text;
        DateTime now = time.GetUtcNow().UtcDateTime;

        if (scope == HaltScope.Module)
        {
            bool active = await db.Halts.AnyAsync(h => h.Scope == HaltScope.Module && h.ReleasedAt == null, cancellationToken);
            if (active)
            {
                return;
            }

            var halt = new RiaHalt { Scope = HaltScope.Module, Reason = text, CreatedAt = now, CreatedByUserId = userId };
            db.Halts.Add(halt);
            await db.SaveChangesAsync(cancellationToken);
            await AuditAsync("ModuleHalted", "Halt", halt.Id, userId, new { reason = text }, now, cancellationToken);
            logger.LogWarning("RIA: module halted by user {UserId}.", userId);
            return;
        }

        if (accountId is not int id)
        {
            throw new ArgumentException("An account halt needs an account id.", nameof(accountId));
        }

        RiaAccount account =
            await db.Accounts.FirstOrDefaultAsync(a => a.Id == id, cancellationToken)
            ?? throw new InvalidOperationException($"Account {id} not found.");
        bool accountHaltActive = await db.Halts.AnyAsync(
            h => h.Scope == HaltScope.Account && h.AccountId == id && h.ReleasedAt == null,
            cancellationToken
        );
        account.IsHalted = true;
        account.HaltReason = text.Length > 512 ? text[..512] : text;
        account.UpdatedAt = now;
        RiaHalt? accountHalt = null;
        if (!accountHaltActive)
        {
            accountHalt = new RiaHalt { Scope = HaltScope.Account, AccountId = id, Reason = text, CreatedAt = now, CreatedByUserId = userId };
            db.Halts.Add(accountHalt);
        }

        await db.SaveChangesAsync(cancellationToken);
        await AuditAsync("AccountHalted", "Account", id, userId, new { reason = text, haltId = accountHalt?.Id }, now, cancellationToken);
        logger.LogWarning("RIA: account {AccountId} halted by user {UserId}.", id, userId);
    }

    public async Task ReleaseAsync(int haltId, int userId, CancellationToken cancellationToken)
    {
        RiaHalt halt =
            await db.Halts.FirstOrDefaultAsync(h => h.Id == haltId, cancellationToken)
            ?? throw new InvalidOperationException($"Halt {haltId} not found.");
        if (halt.ReleasedAt is not null)
        {
            throw new InvalidOperationException($"Halt {haltId} was already released.");
        }

        if (halt.CreatedByUserId == userId)
        {
            throw new InvalidOperationException(
                "A halt must be released by a different user than the one who placed it (maker ≠ checker)."
            );
        }

        DateTime now = time.GetUtcNow().UtcDateTime;
        halt.ReleasedAt = now;
        halt.ReleasedByUserId = userId;

        if (halt.Scope == HaltScope.Account && halt.AccountId is int accountId)
        {
            bool otherActive = await db.Halts.AnyAsync(
                h => h.Id != halt.Id && h.Scope == HaltScope.Account && h.AccountId == accountId && h.ReleasedAt == null,
                cancellationToken
            );
            RiaAccount? account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
            if (account is not null && !otherActive)
            {
                account.IsHalted = false;
                account.HaltReason = null;
                account.UpdatedAt = now;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await AuditAsync(
            halt.Scope == HaltScope.Module ? "ModuleHaltReleased" : "AccountHaltReleased",
            halt.Scope == HaltScope.Module ? "Halt" : "Account",
            halt.Scope == HaltScope.Module ? halt.Id : halt.AccountId ?? halt.Id,
            userId,
            new { haltId = halt.Id, haltedBy = halt.CreatedByUserId },
            now,
            cancellationToken
        );
        logger.LogWarning("RIA: halt {HaltId} released by user {UserId}.", halt.Id, userId);
    }

    public async Task<bool> IsHaltedAsync(int? accountId, CancellationToken cancellationToken)
    {
        if (await db.Halts.AsNoTracking().AnyAsync(h => h.Scope == HaltScope.Module && h.ReleasedAt == null, cancellationToken))
        {
            return true;
        }

        if (accountId is not int id)
        {
            return false;
        }

        bool flagged = await db.Accounts.AsNoTracking().AnyAsync(a => a.Id == id && a.IsHalted, cancellationToken);
        return flagged
            || await db.Halts.AsNoTracking().AnyAsync(h => h.Scope == HaltScope.Account && h.AccountId == id && h.ReleasedAt == null, cancellationToken);
    }

    private async Task AuditAsync(string type, string subjectType, int subjectId, int userId, object payload, DateTime now, CancellationToken cancellationToken)
    {
        db.AuditEvents.Add(
            new RiaAuditEvent
            {
                Type = type,
                SubjectType = subjectType,
                SubjectId = subjectId,
                UserId = userId,
                PayloadJson = RiaJson.Serialize(payload),
                CreatedAt = now,
            }
        );
        await db.SaveChangesAsync(cancellationToken);
    }
}
