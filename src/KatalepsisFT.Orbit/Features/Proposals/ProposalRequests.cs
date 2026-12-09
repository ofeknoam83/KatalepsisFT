// Copied from Katalepsis Horizen.Ria/Features/Proposals/ProposalRequests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Features.Proposals;

public sealed record GenerateProposalCommand(int AccountId, ProposalKind Kind) : IRequest<IRequestEvent>;

public sealed record GetProposalsQuery(ProposalStatus? Status, int? AccountId) : IRequest<IRequestEvent>;

public sealed record GetProposalQuery(int Id) : IRequest<IRequestEvent>;

public sealed record ApproveProposalCommand(int Id, string? Comment) : IRequest<IRequestEvent>;

public sealed record RejectProposalCommand(int Id, string? Comment) : IRequest<IRequestEvent>;

/// <summary>Allowed only while the proposal is PendingApproval or Approved (the executor has not picked it up).</summary>
public sealed record CancelProposalCommand(int Id, string? Comment) : IRequest<IRequestEvent>;

/// <summary>
/// Sets execution parameters on one order (<see cref="OrderId"/>) or on every order of the proposal, while it waits for
/// approval. Any approval already given is withdrawn: it was given for the orders as they were.
/// </summary>
public sealed record SetProposalExecutionCommand(int ProposalId, int? OrderId, ExecutionParametersInput? Input) : IRequest<IRequestEvent>;

internal sealed class GenerateProposalCommandHandler(RiaDbContext db, IProposalService proposals, IExecutionControl control, IUserAccessor user)
    : IRequestHandler<GenerateProposalCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GenerateProposalCommand request, CancellationToken ct)
    {
        if (!Enum.IsDefined(request.Kind))
        {
            return new InvalidEvent("Unknown proposal kind.");
        }

        RiaAccount? account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == request.AccountId, ct);
        if (account is null)
        {
            return new NotFoundEvent();
        }

        if (account.Stage == RiaAccountStage.Closed)
        {
            return new ConflictEvent("The account is closed.");
        }

        if (account.IsHalted || await control.IsHaltedAsync(account.Id, ct))
        {
            return new ConflictEvent("Trading is halted for this account (or the whole module).");
        }

        bool subscribed = await db.Subscriptions.AnyAsync(s => s.AccountId == account.Id && s.EndedAt == null, ct);
        if (!subscribed)
        {
            // Liquidation too: the proposal service evaluates the account through its model.
            return new InvalidEvent("The account follows no model; subscribe it to a model first.");
        }

        if (await db.Proposals.AnyAsync(p => p.AccountId == account.Id && p.Status == ProposalStatus.PendingApproval, ct))
        {
            return new ConflictEvent("The account already has a proposal waiting for approval; approve, reject or cancel it first.");
        }

        // The proposal service writes the "ProposalGenerated" audit row itself.
        ProposalGenerationResult result = await proposals.GenerateAsync(account.Id, request.Kind, user.UserId, ct);
        return new ContentEvent<ProposalGenerationResult>(result);
    }
}

internal sealed class GetProposalsQueryHandler(RiaReadModel read) : IRequestHandler<GetProposalsQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetProposalsQuery request, CancellationToken ct) =>
        new ContentEvent<List<ProposalSummary>>(await read.ProposalSummariesAsync(request.Status, request.AccountId, ct));
}

internal sealed class GetProposalQueryHandler(RiaReadModel read) : IRequestHandler<GetProposalQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetProposalQuery request, CancellationToken ct) =>
        await read.ProposalDetailAsync(request.Id, ct) is { } detail ? new ContentEvent<ProposalDetail>(detail) : new NotFoundEvent();
}

internal sealed class ApproveProposalCommandHandler(RiaDbContext db, RiaReadModel read, IUserAccessor user)
    : IRequestHandler<ApproveProposalCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(ApproveProposalCommand request, CancellationToken ct)
    {
        if (request.Comment?.Length > 1000)
        {
            return new InvalidEvent("Comment is too long (at most 1000 characters).");
        }

        RiaProposal? proposal = await db
            .Proposals.Include(p => p.Account)
            .ThenInclude(a => a!.Wallets)
            .FirstOrDefaultAsync(p => p.Id == request.Id, ct);
        if (proposal is null)
        {
            return new NotFoundEvent();
        }

        if (proposal.Status != ProposalStatus.PendingApproval)
        {
            return new ConflictEvent($"Only proposals waiting for approval can be approved (this one is {proposal.Status}).");
        }

        if (proposal.Account is { } account && account.Mode != proposal.Mode)
        {
            return new ConflictEvent($"The account switched to {account.Mode} after this {proposal.Mode} proposal was generated; generate a new one.");
        }

        if (proposal.Account is { } linked && HoldingsSource.PaperTradingBlocker(linked, linked.Wallets) is { } paperBlocker)
        {
            return new ConflictEvent(paperBlocker);
        }

        bool stillSubscribed = await db.Subscriptions.AnyAsync(
            s => s.AccountId == proposal.AccountId && s.EndedAt == null && s.ModelVersionId == proposal.ModelVersionId,
            ct
        );
        if (!stillSubscribed)
        {
            return new ConflictEvent("The account changed its model after this proposal was generated; generate a new one.");
        }

        // Added here: the same for the client's own rules (assets left out, largest weights). A change of them cancels
        // the proposals that wait; this catches the one that was still being built while they changed.
        if (proposal.Account is { } owner
            && RiaReadModel.SafeDeserialize<RiaAccountRestrictions>(owner.RestrictionsJson).ChangedAt != RiaReadModel.SafeDeserialize<ProposalTargets>(proposal.TargetsJson).RulesChangedAt)
        {
            return new ConflictEvent(DirectIndexing.RulesChange.ChangedSinceProposal);
        }

        // Two proposals of one account built from the same holdings would trade twice: only one may be in flight, and a
        // proposal older than the account's last execution is stale. Any fill counts as an execution, a halted one included.
        bool competing = await db.Proposals.AnyAsync(
            p =>
                p.AccountId == proposal.AccountId
                && p.Id != proposal.Id
                && (
                    p.Status == ProposalStatus.Approved
                    || p.Status == ProposalStatus.Executing
                    || (
                        p.CompletedAt > proposal.CreatedAt
                        && (p.Status == ProposalStatus.Completed || p.Status == ProposalStatus.PartiallyCompleted || p.Orders.Any(o => o.FilledQuantity > 0))
                    )
                ),
            ct
        );
        if (competing)
        {
            return new ConflictEvent("Another proposal of this account is in flight or executed after this one was built; generate a new proposal.");
        }

        List<RiaApproval> existing = await db
            .Approvals.Where(a => a.Subject == ApprovalSubject.Proposal && a.SubjectId == proposal.Id)
            .ToListAsync(ct);
        if (existing.Any(a => a.UserId == user.UserId))
        {
            return new ConflictEvent("You have already decided on this proposal.");
        }

        DateTime now = DateTime.UtcNow;
        var approval = new RiaApproval
        {
            Subject = ApprovalSubject.Proposal,
            SubjectId = proposal.Id,
            UserId = user.UserId,
            UserName = user.UserName,
            Decision = ApprovalDecision.Approved,
            Comment = request.Comment,
            CreatedAt = now,
        };
        db.Approvals.Add(approval);

        int count = ApprovalRules.CountApprovals(existing.Append(approval));
        int required = ApprovalRules.ForProposal(proposal);
        RiaAudit.Add(db, "ProposalApprovalRecorded", AuditTypes.Proposal, proposal.Id, user.UserId, new { count, required, request.Comment });
        if (count >= required)
        {
            proposal.Status = ProposalStatus.Approved;
            proposal.ApprovedAt = now;
            RiaAudit.Add(db, "ProposalApproved", AuditTypes.Proposal, proposal.Id, user.UserId, new { count, required });
        }

        // The decision is bound to the proposal as read: an edit, cancel or other approval that committed meanwhile fails this save.
        // Added here: it is bound to the account's rules as read too. The account is locked for the save (see
        // DirectIndexing/RulesChange.LockAsync), so a change of the rules either finished before, and is seen here, or
        // waits for this approval and then finds the proposal approved.
        proposal.Revision++;
        IRequestEvent? refused = null;
        try
        {
            await db.InTransactionAsync(
                async () =>
                {
                    if (proposal.Account is { } locked && !await DirectIndexing.RulesChange.LockAsync(db, locked.Id, locked.RestrictionsJson, ct))
                    {
                        refused = new ConflictEvent(DirectIndexing.RulesChange.ChangedSinceProposal);
                        return;
                    }

                    await db.SaveChangesAsync(ct);
                },
                ct
            );
        }
        catch (DbUpdateConcurrencyException)
        {
            // Thrown out of the transaction, so the approval and audit rows of this save are rolled back with it.
            refused = new ConflictEvent(RiaConcurrency.ProposalChanged);
        }

        if (refused is not null)
        {
            return refused;
        }

        return new ContentEvent<ProposalDetail>((await read.ProposalDetailAsync(proposal.Id, ct))!);
    }
}

internal sealed class RejectProposalCommandHandler(RiaDbContext db, RiaReadModel read, IUserAccessor user)
    : IRequestHandler<RejectProposalCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(RejectProposalCommand request, CancellationToken ct)
    {
        if (request.Comment?.Length > 1000)
        {
            return new InvalidEvent("Comment is too long (at most 1000 characters).");
        }

        RiaProposal? proposal = await db.Proposals.FirstOrDefaultAsync(p => p.Id == request.Id, ct);
        if (proposal is null)
        {
            return new NotFoundEvent();
        }

        if (proposal.Status != ProposalStatus.PendingApproval)
        {
            return new ConflictEvent($"Only proposals waiting for approval can be rejected (this one is {proposal.Status}).");
        }

        DateTime now = DateTime.UtcNow;
        db.Approvals.Add(
            new RiaApproval
            {
                Subject = ApprovalSubject.Proposal,
                SubjectId = proposal.Id,
                UserId = user.UserId,
                UserName = user.UserName,
                Decision = ApprovalDecision.Rejected,
                Comment = request.Comment,
                CreatedAt = now,
            }
        );
        proposal.Status = ProposalStatus.Rejected;
        proposal.Revision++;
        RiaAudit.Add(db, "ProposalRejected", AuditTypes.Proposal, proposal.Id, user.UserId, new { request.Comment });
        if (await RiaConcurrency.TrySaveAsync(db, ct) is { } conflict)
        {
            return conflict;
        }

        return new ContentEvent<ProposalDetail>((await read.ProposalDetailAsync(proposal.Id, ct))!);
    }
}

internal sealed class CancelProposalCommandHandler(RiaDbContext db, RiaReadModel read, IUserAccessor user)
    : IRequestHandler<CancelProposalCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(CancelProposalCommand request, CancellationToken ct)
    {
        if (request.Comment?.Length > 1000)
        {
            return new InvalidEvent("Comment is too long (at most 1000 characters).");
        }

        RiaProposal? proposal = await db.Proposals.AsNoTracking().FirstOrDefaultAsync(p => p.Id == request.Id, ct);
        if (proposal is null)
        {
            return new NotFoundEvent();
        }

        // Conditional update: the executor may move an Approved proposal to Executing at any moment.
        int changed = await db
            .Proposals.Where(p =>
                p.Id == proposal.Id && (p.Status == ProposalStatus.PendingApproval || p.Status == ProposalStatus.Approved)
            )
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProposalStatus.Cancelled).SetProperty(p => p.Revision, p => p.Revision + 1), ct);
        if (changed == 0)
        {
            ProposalStatus now = await db.Proposals.Where(p => p.Id == proposal.Id).Select(p => p.Status).FirstAsync(ct);
            return new ConflictEvent($"Only proposals waiting for approval or approved but not started can be cancelled (this one is {now}).");
        }

        RiaAudit.Add(db, "ProposalCancelled", AuditTypes.Proposal, proposal.Id, user.UserId, new { from = proposal.Status, request.Comment });
        await db.SaveChangesAsync(ct);
        return new ContentEvent<ProposalDetail>((await read.ProposalDetailAsync(proposal.Id, ct))!);
    }
}

internal sealed class SetProposalExecutionCommandHandler(RiaDbContext db, RiaReadModel read, IUserAccessor user)
    : IRequestHandler<SetProposalExecutionCommand, IRequestEvent>
{
    public const int MaxSlicesPerOrder = 1000;

    public async Task<IRequestEvent> Handle(SetProposalExecutionCommand request, CancellationToken ct)
    {
        ExecutionParametersInput? input = request.Input;
        if (input is null)
        {
            return new InvalidEvent("A request body is required.");
        }

        if (Validate(input, request.OrderId is null) is { } error)
        {
            return new InvalidEvent(error);
        }

        RiaProposal? proposal = await db.Proposals.Include(p => p.Orders).FirstOrDefaultAsync(p => p.Id == request.ProposalId, ct);
        if (proposal is null)
        {
            return new NotFoundEvent();
        }

        if (proposal.Status != ProposalStatus.PendingApproval)
        {
            return new ConflictEvent($"Execution parameters can only be changed while the proposal waits for approval (this one is {proposal.Status}).");
        }

        List<RiaProposalOrder> targets;
        if (request.OrderId is int orderId)
        {
            RiaProposalOrder? order = proposal.Orders.FirstOrDefault(o => o.Id == orderId);
            if (order is null)
            {
                return new NotFoundEvent();
            }

            if (ValidateForOrder(input, order, wholeProposal: false) is { } orderError)
            {
                return new InvalidEvent(orderError);
            }

            targets = [order];
        }
        else
        {
            targets = proposal.Orders.OrderBy(o => o.Sequence).ToList();
            string? orderError = targets.Select(o => ValidateForOrder(input, o, wholeProposal: true)).FirstOrDefault(e => e is not null);
            if (orderError is not null)
            {
                return new InvalidEvent(orderError);
            }
        }

        bool replace = request.OrderId is not null;
        foreach (RiaProposalOrder order in targets)
        {
            Apply(order, input, replace);
        }

        List<RiaApproval> approvals = await db.Approvals.Where(a => a.Subject == ApprovalSubject.Proposal && a.SubjectId == proposal.Id).ToListAsync(ct);
        db.Approvals.RemoveRange(approvals);
        RiaAudit.Add(
            db,
            "ProposalExecutionChanged",
            AuditTypes.Proposal,
            proposal.Id,
            user.UserId,
            new
            {
                orderId = request.OrderId,
                orders = targets.Select(o => o.Id).ToList(),
                input,
                approvalsWithdrawn = approvals.Select(a => a.UserId).Distinct().ToList(),
            }
        );
        // Approvals are decisions on the parameters as they were: an approval (or cancel, or claim) that committed since the
        // status was read makes this save fail instead of leaving an Approved proposal with changed, unapproved parameters.
        proposal.Revision++;
        if (await RiaConcurrency.TrySaveAsync(db, ct) is { } conflict)
        {
            return conflict;
        }

        return new ContentEvent<ProposalDetail>((await read.ProposalDetailAsync(proposal.Id, ct))!);
    }

    /// <summary>Range checks that need no order.</summary>
    internal static string? Validate(ExecutionParametersInput input, bool wholeProposal)
    {
        if (input.Style is { } style && !Enum.IsDefined(style))
        {
            return "Unknown execution style.";
        }

        if (input.Pricing is { } pricing && !Enum.IsDefined(pricing))
        {
            return "Unknown pricing mode.";
        }

        if (input.LimitPrice is <= 0)
        {
            return "The limit price must be positive.";
        }

        if (wholeProposal && input.LimitPrice is not null)
        {
            return "A limit price applies to one order; set it per order.";
        }

        if (input.Style == ExecutionStyle.Limit && input.LimitPrice is null)
        {
            return "A Limit order needs its limit price.";
        }

        if (input.Style is ExecutionStyle.Market && input.LimitPrice is not null)
        {
            return "A Market order has no limit price.";
        }

        if (input.SliceMinQuantity is <= 0 || input.SliceMaxQuantity is <= 0)
        {
            return "Slice quantities must be positive.";
        }

        if (input.SliceMinQuantity is decimal min && input.SliceMaxQuantity is decimal max && min > max)
        {
            return "The minimum slice quantity cannot exceed the maximum.";
        }

        if (input.TwapMinutes is < 0 or > 1440)
        {
            return "The TWAP window must be 0-1440 minutes.";
        }

        if (input.WaitSecondsBetweenOrders is < 0 or > 86_400)
        {
            return "The wait between child orders must be 0-86400 seconds.";
        }

        if (input.KeepAliveSeconds is < 5 or > 86_400)
        {
            return "Keep-alive must be 5-86400 seconds.";
        }

        if (input.PausePrice is <= 0)
        {
            return "The pause price must be positive.";
        }

        if (input.MaxPauses is < 0 or > 1000)
        {
            return "Max pauses must be 0-1000 (empty for unlimited).";
        }

        if (input.MaxPriceDeviation is <= 0 or > 1)
        {
            return "The max price deviation must be in (0, 1].";
        }

        if (input.Leverage is < 1 or > 10)
        {
            return "Leverage must be 1-10.";
        }

        return null;
    }

    /// <summary>Checks against the order itself (quantity, instrument). On the whole proposal, instrument-specific members skip the orders they do not fit.</summary>
    internal static string? ValidateForOrder(ExecutionParametersInput input, RiaProposalOrder order, bool wholeProposal)
    {
        if (input.SliceMaxQuantity is decimal max && order.Quantity / max > MaxSlicesPerOrder)
        {
            return $"{order.Symbol}: a slice of {max} would need more than {MaxSlicesPerOrder} child orders.";
        }

        if (input.SliceMinQuantity is decimal min && min > order.Quantity)
        {
            return $"{order.Symbol}: the minimum slice quantity exceeds the order quantity {order.Quantity}.";
        }

        // On the whole proposal a given bound combines with the bound the order already has.
        decimal? effectiveMin = input.SliceMinQuantity ?? (wholeProposal ? order.SliceMinQuantity : null);
        decimal? effectiveMax = input.SliceMaxQuantity ?? (wholeProposal ? order.SliceMaxQuantity : null);
        if (effectiveMin is decimal lower && effectiveMax is decimal upper && lower > 0 && upper > 0 && !EqualSlicePlanExists(order.Quantity, lower, upper))
        {
            return $"{order.Symbol}: no number of equal slices of {order.Quantity} lies between {lower} and {upper}; widen the range.";
        }

        if (input.MaxPriceDeviation is not null && order.Instrument == InstrumentType.Option && !wholeProposal)
        {
            // Option quotes are in the underlying while the proposal price is in USD: the collar is not enforced on options.
            return $"{order.Symbol}: the max price deviation applies to spot and perp orders only.";
        }

        if (!wholeProposal && input.Leverage is not null && order.Instrument != InstrumentType.Perp)
        {
            return $"{order.Symbol}: leverage applies to perp orders only.";
        }

        if (!wholeProposal && input.Style == ExecutionStyle.Market && order.Instrument == InstrumentType.Option)
        {
            return $"{order.Symbol}: option orders are limit orders.";
        }

        if (!wholeProposal && input.Style is null)
        {
            // The body replaces the order's whole set; without the style a Limit order would silently lose its price.
            return $"{order.Symbol}: the execution style is required when replacing an order's parameters.";
        }

        return null;
    }

    /// <summary>Some n with quantity / n in [min, max]: the executor plans at least ceil(q / max) and at most floor(q / min) slices.</summary>
    internal static bool EqualSlicePlanExists(decimal quantity, decimal min, decimal max) => Math.Ceiling(quantity / max) <= Math.Floor(quantity / min);

    /// <summary>On one order the input replaces the whole set (null clears a nullable setting); on the proposal only given members apply.</summary>
    internal static void Apply(RiaProposalOrder order, ExecutionParametersInput input, bool replace)
    {
        if (input.Style is { } style && !(style == ExecutionStyle.Market && order.Instrument == InstrumentType.Option))
        {
            order.Style = style;
        }

        if (input.Pricing is { } pricing)
        {
            order.Pricing = pricing;
        }

        if (input.TwapMinutes is { } twap)
        {
            order.TwapMinutes = twap;
        }

        if (order.Instrument == InstrumentType.Perp && (replace || input.Leverage is not null))
        {
            order.Leverage = input.Leverage; // null: back to the executor's default of 1x
        }

        if (replace || input.LimitPrice is not null)
        {
            order.LimitPrice = order.Style == ExecutionStyle.Limit ? input.LimitPrice : null;
        }

        if (replace || input.SliceMinQuantity is not null)
        {
            order.SliceMinQuantity = input.SliceMinQuantity;
        }

        if (replace || input.SliceMaxQuantity is not null)
        {
            order.SliceMaxQuantity = input.SliceMaxQuantity;
        }

        if (replace || input.WaitSecondsBetweenOrders is not null)
        {
            order.WaitSecondsBetweenOrders = input.WaitSecondsBetweenOrders;
        }

        if (replace || input.KeepAliveSeconds is not null)
        {
            order.KeepAliveSeconds = input.KeepAliveSeconds;
        }

        if (replace || input.PausePrice is not null)
        {
            order.PausePrice = input.PausePrice;
        }

        if (replace || input.MaxPauses is not null)
        {
            order.MaxPauses = input.MaxPauses;
        }

        if (replace || input.MaxPriceDeviation is not null)
        {
            order.MaxPriceDeviation = order.Instrument == InstrumentType.Option ? null : input.MaxPriceDeviation;
        }
    }
}
