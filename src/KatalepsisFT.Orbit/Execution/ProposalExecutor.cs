// Copied from Katalepsis Horizen.Ria/Execution/ProposalExecutor.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Integration;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>
/// Executes one approved proposal: re-checks halts and venue rules, marks it Executing, then works each parent order
/// in sequence as TWAP slices of child <see cref="RiaOrder"/>s ("RIA-{proposalOrderId}-{n}"). Live/testnet slices are
/// limit orders at mid ± a small offset, cancelled and replaced after a timeout. Restart-safe: open child orders are
/// reconciled with the venue before anything new is placed, and a child is saved before it is sent.
/// </summary>
public sealed class ProposalExecutor(
    RiaDbContext db,
    IVenueGatewayFactory gateways,
    IExecutionControl control,
    IExistingWalletReader walletReader,
    AccountData data,
    MarketSnapshotLoader snapshots,
    IOptions<RiaPlatformOptions> options,
    ExecutionTimings timings,
    TimeProvider time,
    ILogger<ProposalExecutor> logger
)
{
    private sealed record Stop(string Reason, bool Halted);

    private sealed record ChildOutcome(decimal Filled, bool Failed, bool BelowMinimum, Stop? Stop);

    private Dictionary<string, decimal> _prices = new(StringComparer.OrdinalIgnoreCase);

    public async Task<ProposalStatus?> ExecuteAsync(int proposalId, CancellationToken cancellationToken)
    {
        RiaProposal? proposal = await db
            .Proposals.Include(p => p.Account)
            .ThenInclude(a => a!.Wallets)
            .Include(p => p.Account!.Firm)
            .Include(p => p.Orders)
            .ThenInclude(o => o.ChildOrders)
            .AsSplitQuery()
            .FirstOrDefaultAsync(p => p.Id == proposalId, cancellationToken);
        if (proposal?.Account is null)
        {
            return null;
        }

        if (proposal.Status is not (ProposalStatus.Approved or ProposalStatus.Executing))
        {
            if (HasOpenVenueChildren(proposal))
            {
                // A child whose cancellation could not be confirmed when the proposal ended: keep asking the venue so a
                // late fill is recorded and the order reaches a final state (the poll picks such proposals up again).
                await CancelOpenChildrenAsync(proposal, gateways.Get(proposal.Mode), cancellationToken);
            }

            return proposal.Status;
        }

        RiaAccount account = proposal.Account;
        IVenueGateway gateway = gateways.Get(proposal.Mode);

        if (proposal.Status == ProposalStatus.Approved)
        {
            // Claim first (Approved → Executing, conditional), so a Cancel that races this run is never overwritten by
            // the halt or venue-rule outcomes below.
            DateTime startedAt = Now();
            int claimed = await db
                .Proposals.Where(p => p.Id == proposal.Id && p.Status == ProposalStatus.Approved)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(p => p.Status, ProposalStatus.Executing).SetProperty(p => p.StartedAt, startedAt).SetProperty(p => p.Revision, p => p.Revision + 1),
                    cancellationToken
                );
            if (claimed == 0)
            {
                return null;
            }

            await db.Entry(proposal).ReloadAsync(cancellationToken);
            await AuditAsync("ExecutionStarted", proposal, new { mode = proposal.Mode, orders = proposal.Orders.Count }, cancellationToken);

            string? superseded = await SupersededAsync(proposal, cancellationToken);
            if (superseded is not null)
            {
                await FinishAsync(proposal, new Stop(superseded, false), cancellationToken);
                return proposal.Status;
            }

            // The approval checked this too, but a model switch can commit between that check and the approval's own
            // commit; the claim is the last gate before money moves.
            bool stillSubscribed = await db.Subscriptions.AnyAsync(
                s => s.AccountId == proposal.AccountId && s.EndedAt == null && s.ModelVersionId == proposal.ModelVersionId,
                cancellationToken
            );
            if (!stillSubscribed)
            {
                await FinishAsync(
                    proposal,
                    new Stop("The account changed its model after this proposal was approved; generate a new proposal.", false),
                    cancellationToken
                );
                return proposal.Status;
            }
        }

        if (await control.IsHaltedAsync(account.Id, cancellationToken))
        {
            await CancelOpenChildrenAsync(proposal, gateway, cancellationToken);
            await FinishAsync(proposal, new Stop("Halted before execution could continue.", true), cancellationToken);
            return proposal.Status;
        }

        string? venueProblem = await CheckVenueRulesAsync(proposal, account, cancellationToken);
        if (venueProblem is not null)
        {
            await CancelOpenChildrenAsync(proposal, gateway, cancellationToken);
            await FinishAsync(proposal, new Stop(venueProblem, false), cancellationToken);
            return proposal.Status;
        }

        _prices = await LoadPricesAsync(proposal, account, cancellationToken);

        Stop? stop = null;
        foreach (RiaProposalOrder parent in proposal.Orders.OrderBy(o => o.Sequence))
        {
            if (IsParentFinal(parent.Status))
            {
                continue;
            }

            // After a restart the spot parent may already be final: re-derive the stop instead of trusting this run's memory.
            stop = IncompleteSpotGuard(proposal, parent);
            if (stop is not null)
            {
                break;
            }

            stop = await ExecuteParentAsync(proposal, account, parent, gateway, cancellationToken);
            if (stop is not null)
            {
                break;
            }

            stop = DerivativeLegsGuard(proposal, parent);
            if (stop is not null)
            {
                break;
            }
        }

        await FinishAsync(proposal, stop, cancellationToken);
        return proposal.Status;
    }

    /// <summary>
    /// Perp hedges and option legs are sized from the spot targets, not from fills. When a spot leg did not fill
    /// completely, executing them would leave an unhedged perp or an uncovered short option, so the proposal stops.
    /// </summary>
    private static Stop? DerivativeLegsGuard(RiaProposal proposal, RiaProposalOrder finished)
    {
        if (finished.Instrument != InstrumentType.Spot || finished.Status == RiaOrderStatus.Filled)
        {
            return null;
        }

        bool derivativesPending = proposal.Orders.Any(o =>
            o.Sequence > finished.Sequence && o.Instrument != InstrumentType.Spot && !IsParentFinal(o.Status)
        );
        return derivativesPending
            ? new Stop($"Spot order {finished.Symbol} did not fill completely; perp and option legs were not executed.", false)
            : null;
    }

    /// <summary>Before a perp or option parent runs: an earlier spot parent that ended without filling completely stops the proposal.</summary>
    private static Stop? IncompleteSpotGuard(RiaProposal proposal, RiaProposalOrder next)
    {
        if (next.Instrument == InstrumentType.Spot)
        {
            return null;
        }

        RiaProposalOrder? incomplete = proposal.Orders.FirstOrDefault(o =>
            o.Sequence < next.Sequence && o.Instrument == InstrumentType.Spot && IsParentFinal(o.Status) && o.Status != RiaOrderStatus.Filled
        );
        return incomplete is null
            ? null
            : new Stop($"Spot order {incomplete.Symbol} did not fill completely; perp and option legs were not executed.", false);
    }

    /// <summary>
    /// A proposal is built from the account's holdings at generation time. Once another proposal of the account has executed
    /// after that (or is executing now), those holdings are stale and running it would trade twice. "Executed" means any
    /// fill, whatever the final status: a halted proposal with partial fills changed the holdings as well.
    /// </summary>
    private async Task<string?> SupersededAsync(RiaProposal proposal, CancellationToken cancellationToken)
    {
        int? otherId = await db
            .Proposals.AsNoTracking()
            .Where(p =>
                p.AccountId == proposal.AccountId
                && p.Id != proposal.Id
                && (
                    p.Status == ProposalStatus.Executing
                    || (
                        p.CompletedAt > proposal.CreatedAt
                        && (p.Status == ProposalStatus.Completed || p.Status == ProposalStatus.PartiallyCompleted || p.Orders.Any(o => o.FilledQuantity > 0))
                    )
                )
            )
            .OrderBy(p => p.Id)
            .Select(p => (int?)p.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return otherId is int id
            ? $"Proposal {id} of this account executed after this proposal was built, so its holdings are stale; generate a new proposal."
            : null;
    }

    public static bool HasOpenVenueChildren(RiaProposal proposal) =>
        proposal.Orders.Any(o => o.ChildOrders.Any(c => !IsChildFinal(c.Status) && !string.IsNullOrEmpty(c.VenueOrderId)));

    // ---------------------------------------------------------------- parent orders

    private async Task<Stop?> ExecuteParentAsync(
        RiaProposal proposal,
        RiaAccount account,
        RiaProposalOrder parent,
        IVenueGateway gateway,
        CancellationToken cancellationToken
    )
    {
        parent.Status = RiaOrderStatus.Working;
        await db.SaveChangesAsync(cancellationToken);

        foreach (RiaOrder open in parent.ChildOrders.Where(c => !IsChildFinal(c.Status)).ToList())
        {
            Stop? reconcileStop = await ReconcileAsync(proposal, parent, open, gateway, cancellationToken);
            if (reconcileStop is not null)
            {
                FinalizeParent(parent, reconcileStop.Halted);
                await db.SaveChangesAsync(cancellationToken);
                return reconcileStop;
            }
        }

        bool paper = proposal.Mode == ExecutionMode.Paper;
        int slices = PlanSlices(parent);
        // The order's own wait applies before every child order (replacements and retries included); without it the
        // slices are spread over the TWAP window. Paper never waits.
        TimeSpan childInterval = !paper && parent.WaitSecondsBetweenOrders is int waitSeconds ? TimeSpan.FromSeconds(waitSeconds) : TimeSpan.Zero;
        TimeSpan sliceInterval = paper || parent.WaitSecondsBetweenOrders is not null ? TimeSpan.Zero
            : timings.SpreadSlicesOverTwapWindow && slices > 1 ? TimeSpan.FromMinutes((double)parent.TwapMinutes / slices)
            : TimeSpan.Zero;
        int maxChildren = parent.ChildOrders.Count + slices * 4 + 4;
        int slicesDone = 0;
        int consecutiveFailures = 0;
        int pauses = 0;
        bool remainderBelowMinimum = false;
        bool remainderUnfunded = false;
        DateTime? lastChildAt = null;
        Stop? stop = null;

        while (stop is null && !IsDust(parent, Remaining(parent)))
        {
            int slicesLeft = Math.Max(1, slices - slicesDone);
            decimal sliceQuantity = slicesLeft == 1 ? Remaining(parent) : OrderBuilder.Truncate(Remaining(parent) / slicesLeft, 10);
            if (parent.SliceMaxQuantity is decimal maxSlice && maxSlice > 0 && sliceQuantity > maxSlice)
            {
                // Residuals carried forward (lot-size rounding, partial fills) never grow a slice past the trader's maximum.
                sliceQuantity = maxSlice;
            }

            DateTime sliceStart = Now();
            int attempt = 0;
            bool endParent = false;

            while (!IsDust(parent, sliceQuantity))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (parent.ChildOrders.Count >= maxChildren)
                {
                    parent.Error = "Stopped after too many child orders without completing.";
                    endParent = true;
                    break;
                }

                if (await control.IsHaltedAsync(account.Id, cancellationToken))
                {
                    stop = new Stop("Halted during execution.", true);
                    break;
                }

                if (!paper && parent.PausePrice is decimal pausePrice)
                {
                    (Stop? pauseStop, pauses) = await PauseWhilePriceBeyondAsync(proposal, account, parent, gateway, pausePrice, pauses, cancellationToken);
                    if (pauseStop is not null)
                    {
                        stop = pauseStop;
                        break;
                    }
                }

                if (childInterval > TimeSpan.Zero && lastChildAt is DateTime previousChild)
                {
                    await DelayAsync(previousChild + childInterval - Now(), cancellationToken);
                }

                ChildOutcome outcome = await PlaceChildAsync(proposal, account, parent, gateway, Math.Min(sliceQuantity, Remaining(parent)), attempt, cancellationToken);
                lastChildAt = Now();
                if (outcome.Stop is not null)
                {
                    stop = outcome.Stop;
                    break;
                }

                if (outcome.BelowMinimum)
                {
                    // The venue cannot take this residual (below its lot size). When it is the whole remainder the parent
                    // is done; otherwise the residual joins the next slice.
                    if (sliceQuantity >= Remaining(parent))
                    {
                        remainderBelowMinimum = true;
                        endParent = true;
                    }

                    break;
                }

                if (outcome.Failed && paper && parent is { Instrument: InstrumentType.Spot, Side: RiaOrderSide.Buy } && parent.Error == Paper.PaperVenueGateway.OutOfCash)
                {
                    // Added here: the cash is spent, so asking again cannot help. Whether the order is done is decided
                    // below, by how much of it is left (see ExecutionTimings.CashShortfallTolerance).
                    decimal shortUsd = Remaining(parent) * parent.ReferencePrice;
                    remainderUnfunded = parent.FilledQuantity > 0 && shortUsd <= Math.Max(timings.DustUsd, proposal.NavUsd * timings.CashShortfallTolerance);
                    endParent = true;
                    break;
                }

                if (outcome.Failed)
                {
                    consecutiveFailures++;
                    if (consecutiveFailures >= timings.MaxConsecutiveFailures)
                    {
                        parent.Error ??= "Stopped after repeated venue errors.";
                        endParent = true;
                        break;
                    }

                    await DelayAsync(timings.RetryDelay, cancellationToken);
                    continue;
                }

                consecutiveFailures = 0;
                sliceQuantity -= outcome.Filled;
                attempt++;
            }

            if (stop is not null || endParent)
            {
                break;
            }

            slicesDone++;
            if (sliceInterval > TimeSpan.Zero && !IsDust(parent, Remaining(parent)))
            {
                TimeSpan wait = sliceStart + sliceInterval - Now();
                await DelayAsync(wait, cancellationToken);
            }
        }

        if (remainderBelowMinimum && parent.FilledQuantity > 0)
        {
            parent.Error = $"Remaining {Remaining(parent):0.########} is below the venue minimum and was left unfilled.";
        }

        if (remainderUnfunded)
        {
            parent.Error = $"Bought {parent.FilledQuantity:0.########} of {parent.Quantity:0.########}: the cash from the sells came to {Remaining(parent) * parent.ReferencePrice:0.00} USD less than planned.";
        }

        FinalizeParent(parent, stop?.Halted == true, remainderBelowMinimum || remainderUnfunded);
        await db.SaveChangesAsync(cancellationToken);
        return stop;
    }

    private async Task<ChildOutcome> PlaceChildAsync(
        RiaProposal proposal,
        RiaAccount account,
        RiaProposalOrder parent,
        IVenueGateway gateway,
        decimal quantity,
        int attempt,
        CancellationToken cancellationToken
    )
    {
        bool paper = proposal.Mode == ExecutionMode.Paper;
        decimal? limit;
        if (paper)
        {
            limit = PaperPrice(parent);
        }
        else
        {
            (limit, Stop? priceStop, string? priceError) = await LivePriceAsync(parent, gateway, quantity, attempt, cancellationToken);
            if (priceStop is not null)
            {
                return new ChildOutcome(0m, false, false, priceStop);
            }

            if (priceError is not null)
            {
                parent.Error = priceError;
                return new ChildOutcome(0m, true, false, null);
            }
        }

        if (ExecutionCaps.MaxDailyNotionalUsd(account, proposal.Mode, options.Value) is decimal dailyCap)
        {
            decimal executed = await data.GetExecutedTodayUsdAsync(account.Id, Now(), cancellationToken);
            if (executed + quantity * parent.ReferencePrice > dailyCap)
            {
                return new ChildOutcome(0m, false, false, new Stop($"Daily notional cap of {dailyCap:0.##} USD reached ({executed:0.##} USD executed today).", false));
            }
        }

        var child = new RiaOrder
        {
            ClientOrderId = RiaClientOrderIds.For(parent.Id, NextChildNumber(parent)),
            Quantity = quantity,
            LimitPrice = limit,
            Status = RiaOrderStatus.Pending,
            PlacedAt = Now(),
        };
        parent.ChildOrders.Add(child);
        VenueOrderRequest request = BuildRequest(proposal, parent, child);

        if (paper)
        {
            // Child, fills and paper ledger are committed together: a crash leaves nothing half-booked.
            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            VenueOrderResult paperResult = await gateway.PlaceOrderAsync(request, cancellationToken);
            decimal paperFilled = Apply(parent, child, paperResult);
            if (!paperResult.Success)
            {
                child.Status = RiaOrderStatus.Rejected;
                child.Error = Truncate(paperResult.Error ?? "Rejected.");
                parent.Error = child.Error;
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return paperResult.Success
                ? new ChildOutcome(paperFilled, false, false, null)
                : new ChildOutcome(0m, true, false, null);
        }

        // Saved before it is sent, so a restart knows the order may exist on the venue.
        await db.SaveChangesAsync(cancellationToken);
        VenueOrderResult result;
        try
        {
            result = await gateway.PlaceOrderAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The order may or may not exist on the venue, and venues cannot be asked by client order id: never
            // re-send. The child is closed as Failed with the reason and the proposal stops for a human to verify.
            logger.LogError(ex, "RIA: placing {ClientOrderId} threw.", child.ClientOrderId);
            child.Status = RiaOrderStatus.Failed;
            child.Error = Truncate($"Placement outcome unknown, verify on the venue: {ex.Message}");
            child.UpdatedAt = Now();
            parent.Error = child.Error;
            await db.SaveChangesAsync(cancellationToken);
            return new ChildOutcome(0m, false, false, new Stop($"Placement of {child.ClientOrderId} has an unknown outcome; verify on the venue.", false));
        }

        if (!result.Success && result.Error?.StartsWith(VenueErrors.OutcomeUnknown, StringComparison.Ordinal) == true)
        {
            // Same rule as an exception: the order may be live or filled on the venue. Stop for a human to verify.
            logger.LogError("RIA: placing {ClientOrderId} has an unknown outcome.", child.ClientOrderId);
            child.Status = RiaOrderStatus.Failed;
            child.Error = Truncate($"Placement outcome unknown, verify on the venue: {result.Error}");
            child.UpdatedAt = Now();
            parent.Error = child.Error;
            await db.SaveChangesAsync(cancellationToken);
            return new ChildOutcome(0m, false, false, new Stop($"Placement of {child.ClientOrderId} has an unknown outcome; verify on the venue.", false));
        }

        if (!result.Success)
        {
            child.Status = result.Status == RiaOrderStatus.Failed ? RiaOrderStatus.Failed : RiaOrderStatus.Rejected;
            child.Error = Truncate(result.Error ?? "Rejected by the venue.");
            child.UpdatedAt = Now();
            parent.Error = child.Error;
            await db.SaveChangesAsync(cancellationToken);
            bool belowMinimum = result.Error?.StartsWith(VenueErrors.BelowMinimum, StringComparison.Ordinal) == true;
            return new ChildOutcome(0m, !belowMinimum, belowMinimum, null);
        }

        decimal before = child.FilledQuantity;
        Apply(parent, child, result);
        await db.SaveChangesAsync(cancellationToken);
        if (IsChildFinal(child.Status) && child.FilledQuantity == before)
        {
            // Accepted and ended at once without a fill (rejected, expired or cancelled by the venue): a failure to retry
            // after the delay, not a success to re-place immediately.
            parent.Error = child.Error ?? $"{child.ClientOrderId} ended {child.Status} without a fill.";
            return new ChildOutcome(0m, true, false, null);
        }

        DateTime deadline = Now() + (parent.KeepAliveSeconds is int keepAlive ? TimeSpan.FromSeconds(keepAlive) : timings.ChildOrderTimeout);
        while (!IsChildFinal(child.Status) && Now() < deadline)
        {
            await DelayAsync(timings.StatusPollInterval, cancellationToken);
            if (await control.IsHaltedAsync(account.Id, cancellationToken))
            {
                Stop? cancelStop = await CancelChildAsync(proposal, parent, child, gateway, cancellationToken);
                return new ChildOutcome(child.FilledQuantity - before, false, false, new Stop(cancelStop?.Reason ?? "Halted during execution.", true));
            }

            await RefreshChildAsync(proposal, parent, child, gateway, cancellationToken);
            if (IsChildFinal(child.Status) && child.FilledQuantity == before)
            {
                // Ended on the venue side without a fill while it worked: same as an immediate rejection.
                parent.Error = child.Error ?? $"{child.ClientOrderId} ended {child.Status} without a fill.";
                return new ChildOutcome(0m, true, false, null);
            }
        }

        if (!IsChildFinal(child.Status))
        {
            Stop? cancelStop = await CancelChildAsync(proposal, parent, child, gateway, cancellationToken);
            if (cancelStop is not null)
            {
                return new ChildOutcome(child.FilledQuantity - before, false, false, cancelStop);
            }
        }

        return new ChildOutcome(child.FilledQuantity - before, false, false, null);
    }

    /// <summary>Cancels a working child and confirms its final state; stops execution when that cannot be confirmed.</summary>
    private async Task<Stop?> CancelChildAsync(RiaProposal proposal, RiaProposalOrder parent, RiaOrder child, IVenueGateway gateway, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(child.VenueOrderId))
        {
            return new Stop($"Order {child.ClientOrderId} has no venue id and cannot be cancelled; verify on the venue.", false);
        }

        for (int i = 0; i < 3 && !IsChildFinal(child.Status); i++)
        {
            VenueOrderRequest request = BuildRequest(proposal, parent, child);
            bool cancelled = await gateway.CancelOrderAsync(request, child.VenueOrderId, cancellationToken);
            await RefreshChildAsync(proposal, parent, child, gateway, cancellationToken);
            if (!IsChildFinal(child.Status) && cancelled)
            {
                // The venue accepted the cancel but still reports the order open: wait for the update.
                await DelayAsync(timings.StatusPollInterval, cancellationToken);
                await RefreshChildAsync(proposal, parent, child, gateway, cancellationToken);
            }
        }

        if (IsChildFinal(child.Status))
        {
            return null;
        }

        child.Error = "Cancellation could not be confirmed.";
        await db.SaveChangesAsync(cancellationToken);
        return new Stop($"Cancellation of {child.ClientOrderId} could not be confirmed; verify on the venue.", false);
    }

    private async Task RefreshChildAsync(RiaProposal proposal, RiaProposalOrder parent, RiaOrder child, IVenueGateway gateway, CancellationToken cancellationToken)
    {
        VenueOrderResult status = await gateway.GetOrderStatusAsync(BuildRequest(proposal, parent, child), child.VenueOrderId ?? string.Empty, cancellationToken);
        if (status.Success)
        {
            Apply(parent, child, status);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>After a restart: settle a child that was not final, before anything new is placed for its parent.</summary>
    private async Task<Stop?> ReconcileAsync(RiaProposal proposal, RiaProposalOrder parent, RiaOrder child, IVenueGateway gateway, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(child.VenueOrderId))
        {
            if (proposal.Mode == ExecutionMode.Paper)
            {
                child.Status = RiaOrderStatus.Cancelled;
                child.Error = "Not booked before a restart.";
                child.UpdatedAt = Now();
                await db.SaveChangesAsync(cancellationToken);
                return null;
            }

            VenueOrderResult lookup = await gateway.GetOrderStatusAsync(BuildRequest(proposal, parent, child), string.Empty, cancellationToken);
            if (!lookup.Success || string.IsNullOrEmpty(lookup.VenueOrderId))
            {
                child.Status = RiaOrderStatus.Failed;
                child.Error = "Placement state unknown after a restart; verify on the venue.";
                child.UpdatedAt = Now();
                await db.SaveChangesAsync(cancellationToken);
                return new Stop($"Placement state of {child.ClientOrderId} is unknown after a restart; verify on the venue before retrying.", false);
            }

            Apply(parent, child, lookup);
            await db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            await RefreshChildAsync(proposal, parent, child, gateway, cancellationToken);
        }

        return IsChildFinal(child.Status) ? null : await CancelChildAsync(proposal, parent, child, gateway, cancellationToken);
    }

    // ---------------------------------------------------------------- results and status

    /// <summary>Applies a venue result to a child: records a <see cref="RiaFill"/> for any new fill and rolls it up to the parent.</summary>
    private decimal Apply(RiaProposalOrder parent, RiaOrder child, VenueOrderResult result)
    {
        DateTime now = Now();
        if (!string.IsNullOrEmpty(result.VenueOrderId))
        {
            child.VenueOrderId ??= result.VenueOrderId;
        }

        decimal delta = 0m;
        if (result.FilledQuantity > child.FilledQuantity)
        {
            delta = result.FilledQuantity - child.FilledQuantity;
            decimal average = result.AveragePrice > 0 ? result.AveragePrice : child.LimitPrice ?? parent.ReferencePrice;
            decimal fillPrice = (average * result.FilledQuantity - child.AveragePrice * child.FilledQuantity) / delta;
            if (fillPrice <= 0)
            {
                fillPrice = average;
            }

            decimal feeDelta = Math.Max(0m, result.Fee - child.Fee);
            child.Fills.Add(
                new RiaFill
                {
                    Quantity = delta,
                    Price = Math.Round(fillPrice, 10),
                    Fee = feeDelta,
                    FeeAsset = result.FeeAsset,
                    TradeTime = now,
                }
            );
            child.FilledQuantity = result.FilledQuantity;
            child.AveragePrice = Math.Round(average, 10);
            child.Fee = Math.Max(child.Fee, result.Fee);
            child.FeeAsset = result.FeeAsset ?? child.FeeAsset;

            decimal filled = parent.FilledQuantity + delta;
            parent.AveragePrice = Math.Round((parent.AveragePrice * parent.FilledQuantity + fillPrice * delta) / filled, 10);
            parent.FilledQuantity = filled;
            parent.FeesUsd += Math.Round(FeeUsd(parent, feeDelta, result.FeeAsset, fillPrice), 2);
        }

        if (!IsChildFinal(child.Status) || result.Status == RiaOrderStatus.Filled)
        {
            child.Status = result.Success ? result.Status : child.Status;
        }

        if (!result.Success && !string.IsNullOrEmpty(result.Error))
        {
            child.Error = Truncate(result.Error);
        }

        child.UpdatedAt = now;
        return delta;
    }

    private decimal FeeUsd(RiaProposalOrder parent, decimal fee, string? feeAsset, decimal fillPrice)
    {
        if (fee == 0)
        {
            return 0m;
        }

        if (feeAsset is null || RiaAssets.IsUsdStable(feeAsset))
        {
            return fee;
        }

        if (string.Equals(feeAsset, parent.BaseAsset, StringComparison.OrdinalIgnoreCase))
        {
            return parent.Instrument == InstrumentType.Option ? fee * _prices.GetValueOrDefault(parent.BaseAsset) : fee * fillPrice;
        }

        return fee * _prices.GetValueOrDefault(RiaAssets.Normalize(feeAsset));
    }

    private void FinalizeParent(RiaProposalOrder parent, bool halted, bool remainderBelowMinimum = false)
    {
        if (parent.FilledQuantity >= parent.Quantity || IsDust(parent, Remaining(parent)) || (remainderBelowMinimum && parent.FilledQuantity > 0))
        {
            parent.Status = RiaOrderStatus.Filled;
        }
        else if (parent.FilledQuantity > 0)
        {
            parent.Status = RiaOrderStatus.PartiallyFilled;
        }
        else
        {
            parent.Status = halted ? RiaOrderStatus.Cancelled : RiaOrderStatus.Failed;
        }
    }

    private async Task FinishAsync(RiaProposal proposal, Stop? stop, CancellationToken cancellationToken)
    {
        foreach (RiaProposalOrder parent in proposal.Orders.Where(o => !IsParentFinal(o.Status)))
        {
            if (parent.FilledQuantity > 0)
            {
                FinalizeParent(parent, stop?.Halted == true);
            }
            else
            {
                parent.Status = RiaOrderStatus.Cancelled;
                parent.Error ??= stop?.Reason;
            }
        }

        bool anyFill = proposal.Orders.Any(o => o.FilledQuantity > 0);
        bool allFilled = proposal.Orders.Count > 0 && proposal.Orders.All(o => o.Status == RiaOrderStatus.Filled);
        proposal.Status = stop?.Halted == true ? ProposalStatus.Halted
            : allFilled && stop is null ? ProposalStatus.Completed
            : anyFill ? ProposalStatus.PartiallyCompleted
            : ProposalStatus.Failed;
        proposal.Error = stop?.Reason is string reason
            ? Truncate(reason)
            : proposal.Status == ProposalStatus.Completed ? null
            : Truncate(string.Join(" ", proposal.Orders.Where(o => o.Error is not null).Select(o => $"{o.Symbol}: {o.Error}")));
        proposal.CompletedAt = Now();
        proposal.Revision++;
        await db.SaveChangesAsync(cancellationToken);
        await AuditAsync(
            proposal.Status == ProposalStatus.Halted ? "ExecutionHalted" : "ExecutionFinished",
            proposal,
            new
            {
                status = proposal.Status,
                error = proposal.Error,
                filled = proposal.Orders.Count(o => o.Status == RiaOrderStatus.Filled),
                orders = proposal.Orders.Count,
            },
            cancellationToken
        );
        logger.LogInformation("RIA: proposal {ProposalId} finished as {Status}.", proposal.Id, proposal.Status);
    }

    private async Task CancelOpenChildrenAsync(RiaProposal proposal, IVenueGateway gateway, CancellationToken cancellationToken)
    {
        foreach (RiaProposalOrder parent in proposal.Orders)
        {
            foreach (RiaOrder child in parent.ChildOrders.Where(c => !IsChildFinal(c.Status)).ToList())
            {
                try
                {
                    Stop? stop = await ReconcileAsync(proposal, parent, child, gateway, cancellationToken);
                    if (stop is not null)
                    {
                        parent.Error = stop.Reason;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "RIA: cancelling {ClientOrderId} failed.", child.ClientOrderId);
                    parent.Error = Truncate($"Cancelling {child.ClientOrderId} failed: {ex.Message}");
                }
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    // ---------------------------------------------------------------- pre-start checks and prices

    private async Task<string?> CheckVenueRulesAsync(RiaProposal proposal, RiaAccount account, CancellationToken cancellationToken)
    {
        if (account.Mode != proposal.Mode)
        {
            return $"The account switched from {proposal.Mode} to {account.Mode} after the proposal was made.";
        }

        if (HoldingsSource.PaperTradingBlocker(account, account.Wallets) is { } paperBlocker)
        {
            // A wallet was linked after this Paper proposal was made: its funds are now the venue's, so paper fills would be fiction.
            return paperBlocker;
        }

        var walletInfo = new Dictionary<int, ExistingWalletInfo?>();
        var walletUsage = new Dictionary<int, string?>();
        if (proposal.Mode != ExecutionMode.Paper)
        {
            foreach (int walletId in proposal.Orders.Where(o => o.WalletId is not null).Select(o => o.WalletId!.Value).Distinct())
            {
                walletInfo[walletId] = await walletReader.GetAsync(walletId, cancellationToken);
                walletUsage[walletId] = await walletReader.GetActiveUsageAsync(walletId, cancellationToken);
            }
        }

        List<PreTradeCheckResult> checks = PreTradeChecks.RunVenueRules(
            new PreTradeCheckInput
            {
                Account = account,
                Firm = account.Firm,
                Mode = proposal.Mode,
                Build = new OrderBuildResult { Orders = proposal.Orders.OrderBy(o => o.Sequence).ToList() },
                Wallets = account.Wallets.Where(w => w.IsActive).GroupBy(w => w.Role).ToDictionary(g => g.Key, g => g.OrderByDescending(w => w.LinkedAt).First()),
                WalletInfo = walletInfo,
                WalletUsage = walletUsage,
                Options = options.Value,
            }
        );
        List<PreTradeCheckResult> failed = checks.Where(c => !c.Passed).ToList();
        return failed.Count == 0 ? null : "Re-check before execution failed: " + string.Join(" ", failed.Select(c => $"[{c.Code}] {c.Detail}"));
    }

    private async Task<Dictionary<string, decimal>> LoadPricesAsync(RiaProposal proposal, RiaAccount account, CancellationToken cancellationToken)
    {
        var prices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        try
        {
            RiaModelVersion? version = await db.ModelVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == proposal.ModelVersionId, cancellationToken);
            if (version is null)
            {
                return prices;
            }

            ModelDefinition definition = RiaJson.Deserialize<ModelDefinition>(version.DefinitionJson);
            MarketSnapshot market = await snapshots.LoadAsync(definition, [], proposal.Orders.Select(o => o.BaseAsset), cancellationToken);
            foreach ((string asset, decimal price) in market.Prices)
            {
                prices[asset] = price;
            }

            foreach (OptionQuote quote in market.OptionChain)
            {
                prices[quote.InstrumentName] = quote.MarkPriceUsd;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "RIA: fresh prices for proposal {ProposalId} could not be loaded; reference prices are used.", proposal.Id);
        }

        return prices;
    }

    private decimal PaperPrice(RiaProposalOrder parent)
    {
        string key = parent.Instrument == InstrumentType.Option ? parent.Symbol : parent.BaseAsset;
        return _prices.TryGetValue(key, out decimal price) && price > 0 ? price : parent.ReferencePrice;
    }

    private async Task<(decimal? Limit, Stop? Stop, string? Error)> LivePriceAsync(
        RiaProposalOrder parent,
        IVenueGateway gateway,
        decimal quantity,
        int attempt,
        CancellationToken cancellationToken
    )
    {
        if (gateway is not IVenueQuoteSource quotes)
        {
            return (null, null, "The venue gateway cannot quote prices.");
        }

        VenueQuote? quote = await quotes.GetQuoteAsync(QuoteProbe(parent, gateway.Mode, quantity), cancellationToken);
        if (quote is null || quote.Bid <= 0 || quote.Ask <= 0 || quote.Ask < quote.Bid)
        {
            return (null, null, "No valid bid/ask from the venue.");
        }

        decimal mid = quote.Mid;
        if (parent.Instrument != InstrumentType.Option && parent.ReferencePrice > 0)
        {
            decimal deviation = Math.Abs(mid - parent.ReferencePrice) / parent.ReferencePrice;
            if (deviation > (parent.MaxPriceDeviation ?? timings.MaxPriceDeviation))
            {
                return (
                    null,
                    new Stop(
                        $"Price collar: {parent.Symbol} mid {mid:0.########} is {deviation:P1} away from the proposal price {parent.ReferencePrice:0.########}.",
                        false
                    ),
                    null
                );
            }
        }

        switch (parent.Style)
        {
            case ExecutionStyle.Market:
                // No limit: the gateway sends a market order.
                return (null, null, null);
            case ExecutionStyle.Limit when parent.LimitPrice is decimal fixedLimit && fixedLimit > 0:
                // The one price the trader set, on every attempt (never crosses).
                return (fixedLimit, null, null);
        }

        bool cross = parent.Pricing == PricingMode.Taker || attempt > 0;
        decimal offset = timings.PriceOffsetBps / 10_000m;
        decimal limit = parent.Side == RiaOrderSide.Buy
            ? cross ? quote.Ask : Math.Min(mid * (1 + offset), quote.Ask)
            : cross ? quote.Bid : Math.Max(mid * (1 - offset), quote.Bid);
        return (limit, null, null);
    }

    /// <summary>
    /// Pause price (like a fix-balance operation's): a buy waits while the quote is above it, a sell while it is below.
    /// Each episode counts as one pause; past <see cref="RiaProposalOrder.MaxPauses"/> the parent stops instead.
    /// </summary>
    private async Task<(Stop? Stop, int Pauses)> PauseWhilePriceBeyondAsync(
        RiaProposal proposal,
        RiaAccount account,
        RiaProposalOrder parent,
        IVenueGateway gateway,
        decimal pausePrice,
        int pauses,
        CancellationToken cancellationToken
    )
    {
        if (gateway is not IVenueQuoteSource quotes)
        {
            return (null, pauses);
        }

        bool paused = false;
        while (true)
        {
            VenueQuote? quote = await quotes.GetQuoteAsync(QuoteProbe(parent, gateway.Mode, Remaining(parent)), cancellationToken);
            if (quote is null || quote.Bid <= 0 || quote.Ask <= 0)
            {
                return (null, pauses); // the placement itself reports a missing quote
            }

            bool beyond = parent.Side == RiaOrderSide.Buy ? quote.Mid > pausePrice : quote.Mid < pausePrice;
            if (!beyond)
            {
                return (null, pauses);
            }

            if (!paused)
            {
                if (parent.MaxPauses is int max && pauses >= max)
                {
                    return (
                        new Stop(
                            $"{parent.Symbol}: pause price {pausePrice:0.########} reached again (mid {quote.Mid:0.########}) after {pauses} pause(s), the limit for this order.",
                            false
                        ),
                        pauses
                    );
                }

                paused = true;
                pauses++;
                logger.LogInformation("RIA: {Symbol} paused by its pause price {PausePrice} (mid {Mid}), pause {Pauses}.", parent.Symbol, pausePrice, quote.Mid, pauses);
            }

            await DelayAsync(timings.PausePollInterval, cancellationToken);
            if (await control.IsHaltedAsync(account.Id, cancellationToken))
            {
                return (new Stop("Halted during execution.", true), pauses);
            }
        }
    }

    // ---------------------------------------------------------------- helpers

    private static VenueOrderRequest QuoteProbe(RiaProposalOrder parent, ExecutionMode mode, decimal quantity) =>
        new()
        {
            Mode = mode,
            AccountId = parent.Proposal?.AccountId ?? 0,
            WalletId = parent.WalletId,
            Instrument = parent.Instrument,
            BaseAsset = parent.BaseAsset,
            QuoteAsset = parent.QuoteAsset,
            InstrumentName = parent.Instrument == InstrumentType.Option ? parent.Symbol : null,
            Side = parent.Side,
            Quantity = quantity,
            ClientOrderId = RiaClientOrderIds.For(parent.Id, 0),
        };

    /// <summary>
    /// Slices of the plan: by TWAP window and minimum slice notional (capped at MaxSlices), then bounded by the order's own
    /// slice quantity range: never a slice above SliceMaxQuantity (more slices), none below SliceMinQuantity (fewer).
    /// </summary>
    private int PlanSlices(RiaProposalOrder parent)
    {
        int byTime = Math.Max(1, parent.TwapMinutes / Math.Max(1, timings.MinutesPerSlice));
        int byNotional = timings.MinSliceNotionalUsd > 0 ? (int)Math.Max(1m, Math.Floor(parent.NotionalUsd / timings.MinSliceNotionalUsd)) : byTime;
        int slices = Math.Clamp(Math.Min(byTime, byNotional), 1, Math.Max(1, timings.MaxSlices));
        if (parent.SliceMaxQuantity is decimal max && max > 0)
        {
            slices = Math.Max(slices, (int)Math.Min(timings.MaxExplicitSlices, Math.Ceiling(parent.Quantity / max)));
        }

        if (parent.SliceMinQuantity is decimal min && min > 0)
        {
            slices = Math.Min(slices, Math.Max(1, (int)Math.Floor(parent.Quantity / min)));
        }

        return Math.Max(1, slices);
    }

    private static int NextChildNumber(RiaProposalOrder parent)
    {
        int max = 0;
        string prefix = RiaClientOrderIds.For(parent.Id, 0)[..^1];
        foreach (RiaOrder child in parent.ChildOrders)
        {
            if (child.ClientOrderId.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(child.ClientOrderId[prefix.Length..], out int n))
            {
                max = Math.Max(max, n);
            }
        }

        return max + 1;
    }

    private static VenueOrderRequest BuildRequest(RiaProposal proposal, RiaProposalOrder parent, RiaOrder child) =>
        new()
        {
            Mode = proposal.Mode,
            AccountId = proposal.AccountId,
            WalletId = parent.WalletId,
            Instrument = parent.Instrument,
            BaseAsset = parent.BaseAsset,
            QuoteAsset = parent.QuoteAsset,
            InstrumentName = parent.Instrument == InstrumentType.Option ? parent.Symbol : null,
            Side = parent.Side,
            Quantity = child.Quantity,
            LimitPrice = child.LimitPrice,
            Leverage = parent.Leverage,
            ReduceOnly = parent.ReduceOnly,
            ClientOrderId = child.ClientOrderId,
        };

    private static decimal Remaining(RiaProposalOrder parent) => Math.Max(0m, parent.Quantity - parent.FilledQuantity);

    private bool IsDust(RiaProposalOrder parent, decimal quantity)
    {
        if (quantity <= 0)
        {
            return true;
        }

        decimal price = parent.Instrument == InstrumentType.Option ? 0m : parent.ReferencePrice;
        return price > 0 ? quantity * price <= timings.DustUsd : quantity < 0.00000001m;
    }

    public static bool IsChildFinal(RiaOrderStatus status) =>
        status is RiaOrderStatus.Filled or RiaOrderStatus.Cancelled or RiaOrderStatus.Rejected or RiaOrderStatus.Failed;

    /// <summary>Parents are Pending or Working while execution may still act on them; any other status is final.</summary>
    public static bool IsParentFinal(RiaOrderStatus status) => status is not (RiaOrderStatus.Pending or RiaOrderStatus.Working);

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, time, cancellationToken);

    private async Task AuditAsync(string type, RiaProposal proposal, object payload, CancellationToken cancellationToken)
    {
        db.AuditEvents.Add(
            new RiaAuditEvent
            {
                Type = type,
                SubjectType = "Proposal",
                SubjectId = proposal.Id,
                UserId = 0,
                PayloadJson = RiaJson.Serialize(payload),
                CreatedAt = Now(),
            }
        );
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string Truncate(string text) => text.Length <= 2000 ? text : text[..1999] + "…";
}

/// <summary>Error prefixes gateways use so the executor can tell outcomes apart.</summary>
public static class VenueErrors
{
    /// <summary>The (remaining) quantity normalises to zero on the venue (below lot size or minimum).</summary>
    public const string BelowMinimum = "BELOW_MINIMUM:";

    /// <summary>The venue answered PlaceOrder with an error or without an order id: the order may exist. Never re-send.</summary>
    public const string OutcomeUnknown = "OUTCOME_UNKNOWN:";

    /// <summary>The venue explicitly refused the order for lack of balance (a definite rejection).</summary>
    public const string InsufficientBalance = "INSUFFICIENT_BALANCE:";
}
