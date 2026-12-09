// Copied from Katalepsis Horizen.Ria.Tests/Features/ProposalExecutionParametersTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Proposals;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

/// <summary>Per-order execution parameters set by a trader before approval (the RIA counterpart of a fix-balance operation's trade settings).</summary>
public class ProposalExecutionParametersTests : IDisposable
{
    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    private static readonly ExecutionParametersInput Empty = new(null, null, null, null, null, null, null, null, null, null, null, null);

    /// <summary>A single-order body: it replaces the whole set, so it states the style.</summary>
    private static readonly ExecutionParametersInput Replace = Empty with { Style = ExecutionStyle.Twap };

    private Task<IRequestEvent> Set(int proposalId, int? orderId, ExecutionParametersInput input, IUserAccessor? user = null) =>
        new SetProposalExecutionCommandHandler(_t.Db, _t.ReadModel(), user ?? TestUsers.Trader(7)).Handle(new SetProposalExecutionCommand(proposalId, orderId, input), default);

    private (RiaProposal Proposal, RiaProposalOrder Spot, RiaProposalOrder Perp) Setup(ProposalStatus status = ProposalStatus.PendingApproval)
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaAccount account = Seed.Account(_t.Db, firm, ExecutionMode.Testnet);
        RiaModelVersion version = Seed.Model(_t.Db, $"m-{Guid.NewGuid():N}"[..12]);
        SeedExtras.Subscribe(_t.Db, account, version);
        RiaProposal proposal = Seed.Proposal(_t.Db, account, version.Id, makerUserId: 5, ExecutionMode.Testnet, status);
        var spot = new RiaProposalOrder
        {
            ProposalId = proposal.Id,
            Sequence = 1,
            Instrument = InstrumentType.Spot,
            Symbol = "BTC/USDT",
            BaseAsset = "BTC",
            QuoteAsset = "USDT",
            Side = RiaOrderSide.Buy,
            Quantity = 0.5m,
            ReferencePrice = 50_000m,
            NotionalUsd = 25_000m,
            Style = ExecutionStyle.Twap,
            TwapMinutes = 30,
        };
        var perp = new RiaProposalOrder
        {
            ProposalId = proposal.Id,
            Sequence = 2,
            Instrument = InstrumentType.Perp,
            Symbol = "BTC-PERP",
            BaseAsset = "BTC",
            QuoteAsset = "USDT",
            Side = RiaOrderSide.Sell,
            Quantity = 0.5m,
            ReferencePrice = 50_000m,
            NotionalUsd = 25_000m,
            Leverage = 1,
            Style = ExecutionStyle.Twap,
            TwapMinutes = 30,
        };
        _t.Db.ProposalOrders.AddRange(spot, perp);
        _t.Db.SaveChanges();
        return (proposal, spot, perp);
    }

    [Fact]
    public async Task Setting_one_orders_parameters_replaces_its_set_withdraws_approvals_and_is_audited()
    {
        (RiaProposal proposal, RiaProposalOrder spot, _) = Setup();
        _t.Db.Approvals.Add(new RiaApproval { Subject = ApprovalSubject.Proposal, SubjectId = proposal.Id, UserId = 9, UserName = "u9", Decision = ApprovalDecision.Approved, CreatedAt = DateTime.UtcNow });
        spot.KeepAliveSeconds = 120; // cleared below: the body replaces the whole set
        _t.Db.SaveChanges();
        var input = new ExecutionParametersInput(ExecutionStyle.Limit, PricingMode.Taker, 49_500m, 0.05m, 0.1m, 45, 20, null, 51_000m, 2, 0.02m, null);

        IRequestEvent result = await Set(proposal.Id, spot.Id, input);

        ProposalDetail detail = result.ShouldBeOfType<ContentEvent<ProposalDetail>>().GetData();
        ExecutionParametersDto execution = detail.Orders.Single(o => o.Id == spot.Id).Execution;
        execution.ShouldBe(new ExecutionParametersDto(ExecutionStyle.Limit, PricingMode.Taker, 49_500m, 0.05m, 0.1m, 45, 20, null, 51_000m, 2, 0.02m, null));
        detail.Orders.Single(o => o.Id != spot.Id).Execution.Style.ShouldBe(ExecutionStyle.Twap);
        detail.ApprovalCount.ShouldBe(0);
        detail.ExecutionDefaults.KeepAliveSeconds.ShouldBe(60);
        await using var db = _t.NewContext();
        (await db.Approvals.CountAsync(a => a.SubjectId == proposal.Id)).ShouldBe(0);
        RiaAuditEvent audit = await db.AuditEvents.SingleAsync(e => e.Type == "ProposalExecutionChanged");
        audit.PayloadJson.ShouldContain("\"approvalsWithdrawn\":[9]");
    }

    [Fact]
    public async Task Whole_proposal_applies_only_the_members_given_and_leverage_only_to_perps()
    {
        (RiaProposal proposal, RiaProposalOrder spot, RiaProposalOrder perp) = Setup();
        spot.PausePrice = 52_000m;
        _t.Db.SaveChanges();

        IRequestEvent result = await Set(proposal.Id, null, Empty with { WaitSecondsBetweenOrders = 30, KeepAliveSeconds = 90, Leverage = 3 });

        ProposalDetail detail = result.ShouldBeOfType<ContentEvent<ProposalDetail>>().GetData();
        detail.Orders.ShouldAllBe(o => o.Execution.WaitSecondsBetweenOrders == 30 && o.Execution.KeepAliveSeconds == 90);
        detail.Orders.Single(o => o.Id == spot.Id).Execution.PausePrice.ShouldBe(52_000m); // untouched: not given
        detail.Orders.Single(o => o.Id == spot.Id).Execution.Leverage.ShouldBeNull();
        detail.Orders.Single(o => o.Id == perp.Id).Execution.Leverage.ShouldBe(3);
    }

    [Fact]
    public async Task Parameters_cannot_change_once_the_proposal_left_pending_approval()
    {
        (RiaProposal proposal, RiaProposalOrder spot, _) = Setup(ProposalStatus.Approved);

        (await Set(proposal.Id, spot.Id, Empty with { KeepAliveSeconds = 30 })).ShouldBeOfType<ConflictEvent>();
        (await Set(proposal.Id, 999_999, Empty)).ShouldBeOfType<ConflictEvent>(); // status is checked before the order lookup
        (await Set(999_999, null, Empty)).ShouldBeOfType<NotFoundEvent>();
    }

    public static TheoryData<ExecutionParametersInput, string> Invalid =>
        new()
        {
            { Empty with { Style = ExecutionStyle.Limit }, "limit price" },
            { Empty with { Style = ExecutionStyle.Market, LimitPrice = 1m }, "no limit price" },
            { Replace with { SliceMinQuantity = 0.2m, SliceMaxQuantity = 0.1m }, "cannot exceed" },
            { Replace with { KeepAliveSeconds = 1 }, "Keep-alive" },
            { Replace with { MaxPriceDeviation = 2m }, "deviation" },
            { Replace with { Leverage = 50 }, "Leverage" },
            { Replace with { PausePrice = -1m }, "pause price" },
            { Replace with { SliceMaxQuantity = 0.0001m }, "more than" }, // 0.5 / 0.0001 = 5000 slices
            { Replace with { SliceMinQuantity = 1m }, "exceeds the order quantity" },
            { Replace with { SliceMinQuantity = 0.2m, SliceMaxQuantity = 0.22m }, "equal slices" }, // 0.5: at least 3 slices, at most 2
            { Replace with { Leverage = 2 }, "perp orders only" },
            { Empty with { KeepAliveSeconds = 90 }, "style is required" }, // a replacement without the style would drop a Limit price
        };

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task Out_of_range_or_mismatched_parameters_are_refused(ExecutionParametersInput input, string reason)
    {
        (RiaProposal proposal, RiaProposalOrder spot, _) = Setup();

        IRequestEvent result = await Set(proposal.Id, spot.Id, input);

        result.ShouldBeOfType<InvalidEvent>().GetReason().ShouldNotBeNull().ShouldContain(reason);
        (await _t.NewContext().ProposalOrders.SingleAsync(o => o.Id == spot.Id)).KeepAliveSeconds.ShouldBeNull();
    }

    [Fact]
    public async Task A_limit_price_is_refused_for_the_whole_proposal()
    {
        (RiaProposal proposal, _, _) = Setup();

        (await Set(proposal.Id, null, Empty with { Style = ExecutionStyle.Limit, LimitPrice = 49_000m })).ShouldBeOfType<InvalidEvent>().GetReason().ShouldNotBeNull().ShouldContain("per order");
    }

    // ---------------------------------------------------------------- review follow-ups (PR 829)

    [Fact]
    public async Task Clearing_the_leverage_of_a_perp_order_restores_the_default()
    {
        (RiaProposal proposal, _, RiaProposalOrder perp) = Setup();
        perp.Leverage = 5;
        _t.Db.SaveChanges();

        IRequestEvent result = await Set(proposal.Id, perp.Id, Replace);

        result.ShouldBeOfType<ContentEvent<ProposalDetail>>().GetData().Orders.Single(o => o.Id == perp.Id).Execution.Leverage.ShouldBeNull();
        (await _t.NewContext().ProposalOrders.SingleAsync(o => o.Id == perp.Id)).Leverage.ShouldBeNull();
    }

    [Fact]
    public async Task A_price_collar_is_refused_on_an_option_order_and_skipped_for_it_by_a_batch()
    {
        (RiaProposal proposal, RiaProposalOrder spot, _) = Setup();
        var option = new RiaProposalOrder
        {
            ProposalId = proposal.Id,
            Sequence = 3,
            Instrument = InstrumentType.Option,
            Symbol = "BTC-27MAR26-60000-C",
            BaseAsset = "BTC",
            QuoteAsset = "USD",
            Side = RiaOrderSide.Sell,
            Quantity = 0.5m,
            ReferencePrice = 1_000m,
            NotionalUsd = 500m,
            Style = ExecutionStyle.Limit,
            TwapMinutes = 30,
        };
        _t.Db.ProposalOrders.Add(option);
        _t.Db.SaveChanges();

        IRequestEvent single = await Set(proposal.Id, option.Id, Replace with { Style = ExecutionStyle.Limit, LimitPrice = 0.02m, MaxPriceDeviation = 0.01m });
        IRequestEvent batch = await Set(proposal.Id, null, Empty with { MaxPriceDeviation = 0.01m });

        single.ShouldBeOfType<InvalidEvent>().GetReason().ShouldNotBeNull().ShouldContain("spot and perp");
        ProposalDetail detail = batch.ShouldBeOfType<ContentEvent<ProposalDetail>>().GetData();
        detail.Orders.Single(o => o.Id == spot.Id).Execution.MaxPriceDeviation.ShouldBe(0.01m);
        detail.Orders.Single(o => o.Id == option.Id).Execution.MaxPriceDeviation.ShouldBeNull();
    }

    [Fact]
    public async Task Slice_bounds_given_for_the_whole_proposal_combine_with_the_bounds_an_order_already_has()
    {
        (RiaProposal proposal, RiaProposalOrder spot, _) = Setup();
        spot.SliceMaxQuantity = 0.22m; // 0.5 BTC: at least 3 slices
        _t.Db.SaveChanges();

        // At least 0.2 per slice allows at most 2: no plan fits both bounds.
        (await Set(proposal.Id, null, Empty with { SliceMinQuantity = 0.2m })).ShouldBeOfType<InvalidEvent>().GetReason().ShouldNotBeNull().ShouldContain("equal slices");
        (await Set(proposal.Id, null, Empty with { SliceMinQuantity = 0.15m })).ShouldBeOfType<ContentEvent<ProposalDetail>>();
    }

    [Fact]
    public async Task Editing_a_proposal_approved_meanwhile_is_a_conflict_not_an_unapproved_change()
    {
        // The handler's context read the proposal as PendingApproval (Setup tracks it); the approval commits in between.
        (RiaProposal proposal, RiaProposalOrder spot, _) = Setup();
        await using (RiaDbContext other = _t.NewContext())
        {
            RiaProposal approved = await other.Proposals.SingleAsync(p => p.Id == proposal.Id);
            approved.Status = ProposalStatus.Approved;
            approved.Revision++;
            await other.SaveChangesAsync();
        }

        IRequestEvent result = await Set(proposal.Id, spot.Id, Replace with { KeepAliveSeconds = 90 });

        result.ShouldBeOfType<ConflictEvent>().GetReason().ShouldNotBeNull().ShouldContain("changed while");
        RiaProposalOrder after = await _t.NewContext().ProposalOrders.SingleAsync(o => o.Id == spot.Id);
        after.KeepAliveSeconds.ShouldBeNull();
    }

    [Fact]
    public async Task A_stale_status_write_fails_on_the_revision_token()
    {
        (RiaProposal proposal, _, _) = Setup();
        await using RiaDbContext other = _t.NewContext();
        RiaProposal stale = await other.Proposals.SingleAsync(p => p.Id == proposal.Id);
        proposal.Status = ProposalStatus.Approved;
        proposal.Revision++;
        _t.Db.SaveChanges();

        stale.Status = ProposalStatus.Cancelled;
        stale.Revision++;

        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => other.SaveChangesAsync());
    }
}
