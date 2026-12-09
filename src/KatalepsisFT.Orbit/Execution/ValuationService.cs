// Copied from Katalepsis Horizen.Ria/Execution/ValuationService.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>
/// Writes a <see cref="RiaPositionSnapshot"/> for every account that is not closed and that follows a model or has a linked
/// wallet (<see cref="ValueAccountAsync"/> values any account that is not closed on request, e.g. after a wallet change).
/// HoldingsJson is a <see cref="HoldingLine"/>[] with the engine's (policy-applied) target weight per line (design §6);
/// without a model the lines carry no target. NAV = spot values + perp unrealised PnL + option values. Holdings come from
/// the linked wallets when there are any, else from the paper ledger (<see cref="HoldingsSource"/>).
/// </summary>
public sealed class ValuationService(
    RiaDbContext db,
    AccountData data,
    AccountEvaluator evaluator,
    TimeProvider time,
    ILogger<ValuationService> logger
) : IAccountValuationService
{
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        List<int> accountIds = await db
            .Accounts.AsNoTracking()
            // Changed from Katalepsis, which leaves example accounts out: here they stand on real prices and are valued too.
            .Where(a =>
                a.Stage != RiaAccountStage.Closed
                && (a.Subscriptions.Any(s => s.EndedAt == null) || a.Wallets.Any(w => w.IsActive))
            )
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);

        int written = 0;
        foreach (int accountId in accountIds)
        {
            try
            {
                if (await ValueAccountAsync(accountId, cancellationToken) is not null)
                {
                    written++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "RIA: valuation of account {AccountId} failed.", accountId);
            }
        }

        return written;
    }

    public async Task<RiaPositionSnapshot?> ValueAccountAsync(int accountId, CancellationToken cancellationToken)
    {
        RiaAccount? account = await db
            .Accounts.AsNoTracking()
            .Include(a => a.Wallets)
            .Include(a => a.Firm)
            .FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null || account.Stage == RiaAccountStage.Closed)
        {
            // Closed accounts keep their last snapshot.
            return null;
        }

        AccountModelContext? model = await data.LoadModelAsync(account, cancellationToken);
        bool hasWallets = HoldingsSource.HasWallets(account.Wallets);

        AccountValuation valuation = model is null
            ? (await evaluator.ValueHoldingsAsync(account, null, cancellationToken)).Valuation
            : (await evaluator.EvaluateAsync(account, model, ProposalKind.Rebalance, cancellationToken)).Valuation;
        if (valuation.MissingPrices.Count > 0)
        {
            // A held instrument without a price would understate NAV and misstate drift: write nothing this round.
            logger.LogWarning(
                "RIA: valuation of account {AccountId} skipped, no price for {Instruments}.",
                account.Id,
                string.Join(",", valuation.MissingPrices)
            );
            return null;
        }

        var snapshot = new RiaPositionSnapshot
        {
            AccountId = account.Id,
            AsOf = time.GetUtcNow().UtcDateTime,
            NavUsd = Math.Round(valuation.NavUsd, 2),
            HoldingsJson = RiaJson.Serialize(valuation.Lines),
            Source = hasWallets ? "Venue" : "Paper",
        };
        db.PositionSnapshots.Add(snapshot);
        await db.SaveChangesAsync(cancellationToken);
        return snapshot;
    }
}
