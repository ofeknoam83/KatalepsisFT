// Copied from Katalepsis Horizen.Ria.Tests/Execution/ProposalServiceTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

public sealed class ProposalServiceTests : IDisposable
{
    private const int UserId = 42;
    private readonly ExecutionFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private async Task<(ProposalGenerationResult Result, RiaProposal? Proposal)> GenerateAsync(
        int accountId,
        IVenueGatewayFactory? gateways = null,
        ProposalKind kind = ProposalKind.Rebalance
    )
    {
        await using RiaDbContext db = _fixture.NewDb();
        ProposalGenerationResult result = await _fixture.ProposalService(db, gateways).GenerateAsync(accountId, kind, UserId, CancellationToken.None);
        await using RiaDbContext read = _fixture.NewDb();
        RiaProposal? proposal = result.ProposalId is int id
            ? await read.Proposals.Include(p => p.Orders).SingleAsync(p => p.Id == id)
            : null;
        return (result, proposal);
    }

    [Fact]
    public async Task Paper_proposal_is_saved_pending_with_targets_checks_and_an_audit_event()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId);

        result.Success.ShouldBeTrue(result.Error);
        proposal.ShouldNotBeNull();
        proposal.Status.ShouldBe(ProposalStatus.PendingApproval);
        proposal.Mode.ShouldBe(ExecutionMode.Paper);
        proposal.RequiredApprovals.ShouldBe(1);
        proposal.CreatedByUserId.ShouldBe(UserId);
        proposal.NavUsd.ShouldBe(10_000m);
        proposal.Error.ShouldBeNull();
        proposal.Orders.OrderBy(o => o.Sequence).Select(o => (o.Symbol, o.Side)).ShouldBe([("BTC/USDT", RiaOrderSide.Buy), ("ETH/USDT", RiaOrderSide.Buy)]);
        proposal.Orders.ShouldAllBe(o => o.MarketCode == null && o.WalletId == null && o.TwapMinutes == 30 && o.Status == RiaOrderStatus.Pending);

        ProposalTargets targets = RiaJson.Deserialize<ProposalTargets>(proposal.TargetsJson);
        targets.NavUsd.ShouldBe(10_000m);
        targets.Target.SpotWeights.Keys.ShouldBe(["BTC", "ETH", "USDT"], ignoreOrder: true); // model USDC mapped to the account's USDT
        targets.WeightsAfter["BTC"].ShouldBe(0.5m, 0.002m);
        targets.WeightsAfter["USDT"].ShouldBe(0.2m, 0.002m);
        targets.EstimatedCostBps.ShouldBe(10m);
        targets.HoldingsBefore.Single(l => l.Quantity != 0).Asset.ShouldBe("USDT");
        targets.HoldingsBefore.Single(l => l.Asset == "BTC").TargetWeight.ShouldBe(0.5m);
        proposal.TargetsJson.ShouldContain("\"weightsAfter\"");

        PreTradeCheckResult[] checks = RiaJson.Deserialize<List<PreTradeCheckResult>>(proposal.ChecksJson).ToArray();
        checks.ShouldNotBeEmpty();
        checks.ShouldAllBe(c => c.Passed);
        result.Checks.Count.ShouldBe(checks.Length);

        await using RiaDbContext db = _fixture.NewDb();
        RiaAuditEvent audit = await db.AuditEvents.SingleAsync(a => a.SubjectType == "Proposal" && a.SubjectId == proposal.Id);
        audit.Type.ShouldBe("ProposalGenerated");
        audit.UserId.ShouldBe(UserId);
    }

    [Fact]
    public async Task Paper_proposal_is_refused_once_a_wallet_is_linked()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            ExecutionMode.Paper,
            wallets: [ExecutionFixture.Link(5, RiaMarketCodes.BinanceTestnet)]
        );

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId);

        result.Success.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
        result.Error.ShouldContain("Testnet or Live");
        proposal.ShouldBeNull();
    }

    [Fact]
    public async Task Testnet_proposal_needs_one_approval_and_routes_orders_to_the_linked_wallet()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            ExecutionMode.Testnet,
            wallets: [ExecutionFixture.Link(5, RiaMarketCodes.BinanceTestnet)]
        );
        await using RiaDbContext db = _fixture.NewDb();
        IVenueGatewayFactory gateways = _fixture.Factory(
            db,
            testnet: _fixture.VenueGateway(ExecutionMode.Testnet, new VenueHoldings { SpotQuantities = new Dictionary<string, decimal> { ["USDT"] = 20_000m } })
        );

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId, gateways);

        result.Success.ShouldBeTrue(result.Error);
        proposal!.RequiredApprovals.ShouldBe(1);
        proposal.Mode.ShouldBe(ExecutionMode.Testnet);
        proposal.NavUsd.ShouldBe(20_000m);
        proposal.Orders.ShouldAllBe(o => o.WalletId == 5 && o.MarketCode == RiaMarketCodes.BinanceTestnet);
        await _fixture.Wallets.Received().GetActiveUsageAsync(5, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Wallet_in_use_elsewhere_saves_a_rejected_proposal_with_the_reason()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            ExecutionMode.Testnet,
            wallets: [ExecutionFixture.Link(5, RiaMarketCodes.BinanceTestnet)]
        );
        _fixture.Wallets.GetActiveUsageAsync(5, Arg.Any<CancellationToken>()).Returns("Bot DIAMM #3");
        await using RiaDbContext db = _fixture.NewDb();
        IVenueGatewayFactory gateways = _fixture.Factory(
            db,
            testnet: _fixture.VenueGateway(ExecutionMode.Testnet, new VenueHoldings { SpotQuantities = new Dictionary<string, decimal> { ["USDT"] = 20_000m } })
        );

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId, gateways);

        result.Success.ShouldBeFalse();
        proposal.ShouldNotBeNull();
        proposal.Status.ShouldBe(ProposalStatus.Rejected);
        proposal.Error!.ShouldContain(CheckCodes.WalletFree);
        proposal.Error!.ShouldContain("Bot DIAMM #3");
        result.Checks.Single(c => c.Code == CheckCodes.WalletFree).Passed.ShouldBeFalse();
    }

    [Fact]
    public async Task Testnet_account_linked_to_a_live_venue_is_rejected()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            ExecutionMode.Testnet,
            wallets: [ExecutionFixture.Link(6, RiaMarketCodes.Kucoin)]
        );
        await using RiaDbContext db = _fixture.NewDb();
        IVenueGatewayFactory gateways = _fixture.Factory(
            db,
            testnet: _fixture.VenueGateway(ExecutionMode.Testnet, new VenueHoldings { SpotQuantities = new Dictionary<string, decimal> { ["USDT"] = 20_000m } })
        );

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId, gateways);

        result.Success.ShouldBeFalse();
        proposal!.Status.ShouldBe(ProposalStatus.Rejected);
        proposal.Error!.ShouldContain(CheckCodes.ModeVenue);
    }

    [Fact]
    public async Task Live_orders_above_the_platform_cap_are_rejected()
    {
        _fixture.Options.MaxLiveOrderUsd = 1_000m;
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            ExecutionMode.Live,
            wallets: [ExecutionFixture.Link(7, RiaMarketCodes.Kucoin)]
        );
        await using RiaDbContext db = _fixture.NewDb();
        IVenueGatewayFactory gateways = _fixture.Factory(
            db,
            live: _fixture.VenueGateway(ExecutionMode.Live, new VenueHoldings { SpotQuantities = new Dictionary<string, decimal> { ["USDT"] = 20_000m } })
        );

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId, gateways);

        proposal!.Status.ShouldBe(ProposalStatus.Rejected);
        proposal.RequiredApprovals.ShouldBe(1);
        result.Checks.Single(c => c.Code == CheckCodes.MaxOrder).Passed.ShouldBeFalse();
        result.Checks.Where(c => !c.Passed).Select(c => c.Code).ShouldBe([CheckCodes.MaxOrder]);
    }

    [Fact]
    public async Task Excluded_assets_are_not_bought_and_their_weight_stays_in_cash()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            restrictions: new RiaAccountRestrictions { ExcludedAssets = ["ETH"] }
        );

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId);

        result.Success.ShouldBeTrue(result.Error);
        proposal!.Orders.Select(o => o.BaseAsset).ShouldBe(["BTC"]);
        ProposalTargets targets = RiaJson.Deserialize<ProposalTargets>(proposal.TargetsJson);
        targets.Target.SpotWeights.ShouldNotContainKey("ETH");
        targets.WeightsAfter["USDT"].ShouldBe(0.5m, 0.002m);
        result.Checks.Single(c => c.Code == CheckCodes.Restricted).Detail.ShouldContain("ETH");
    }

    [Fact]
    public async Task Perp_model_on_an_account_without_derivatives_is_rejected_and_never_trades_perps()
    {
        ModelDefinition definition = ExecutionFixture.Balanced();
        definition.Perp = new PerpSleeve { Mode = "basis", Assets = ["BTC"], HedgeRatio = 1m };
        int accountId = _fixture.SeedAccount(definition, derivativesAllowed: false);

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId);

        result.Success.ShouldBeFalse();
        proposal!.Status.ShouldBe(ProposalStatus.Rejected);
        proposal.Orders.ShouldAllBe(o => o.Instrument == InstrumentType.Spot);
        proposal.Error!.ShouldContain(CheckCodes.DerivativesAllowed);
    }

    [Fact]
    public async Task Perp_model_is_rejected_when_the_firm_does_not_allow_derivatives()
    {
        ModelDefinition definition = ExecutionFixture.Balanced();
        definition.Perp = new PerpSleeve { Mode = "basis", Assets = ["BTC"], HedgeRatio = 1m };
        int accountId = _fixture.SeedAccount(definition, derivativesAllowed: true, policy: new RiaPolicy { DerivativesAllowed = false, MaxWeightPerAsset = 1m });

        (ProposalGenerationResult result, _) = await GenerateAsync(accountId);

        result.Checks.Single(c => c.Code == CheckCodes.DerivativesAllowed).Passed.ShouldBeFalse();
        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task Perp_sleeve_trades_after_spot_when_derivatives_are_allowed()
    {
        ModelDefinition definition = ExecutionFixture.Balanced();
        definition.Perp = new PerpSleeve { Mode = "basis", Assets = ["BTC"], HedgeRatio = 1m };
        int accountId = _fixture.SeedAccount(definition, derivativesAllowed: true);

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId);

        result.Success.ShouldBeTrue(result.Error);
        List<RiaProposalOrder> orders = proposal!.Orders.OrderBy(o => o.Sequence).ToList();
        orders.Last().Instrument.ShouldBe(InstrumentType.Perp);
        orders.Last().Side.ShouldBe(RiaOrderSide.Sell);
        orders.Last().Quantity.ShouldBe(0.1m);
        orders.Last().Leverage.ShouldBe(1);
    }

    [Fact]
    public async Task Fully_invested_model_passes_the_balance_check()
    {
        ModelDefinition definition = ExecutionFixture.Balanced();
        definition.Weights = new Dictionary<string, decimal> { ["BTC"] = 1m };
        int accountId = _fixture.SeedAccount(definition);

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId);

        result.Success.ShouldBeTrue(result.Error);
        proposal!.Orders.Single().NotionalUsd.ShouldBeLessThan(10_000m);
    }

    [Fact]
    public async Task Halted_account_gets_no_proposal()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        await using (RiaDbContext db = _fixture.NewDb())
        {
            await _fixture.Control(db).HaltAsync(HaltScope.Account, accountId, "client asked", 1, CancellationToken.None);
        }

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId);

        result.Success.ShouldBeFalse();
        proposal.ShouldBeNull();
        result.Checks.Single().Code.ShouldBe(CheckCodes.Halt);
    }

    [Fact]
    public async Task Module_halt_prevents_new_proposals()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        await using (RiaDbContext db = _fixture.NewDb())
        {
            await _fixture.Control(db).HaltAsync(HaltScope.Module, null, "incident", 1, CancellationToken.None);
        }

        (ProposalGenerationResult result, _) = await GenerateAsync(accountId);

        result.Success.ShouldBeFalse();
        result.Error!.ShouldContain("module is halted");
    }

    [Fact]
    public async Task A_second_proposal_is_refused_while_one_is_open()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        (ProposalGenerationResult first, _) = await GenerateAsync(accountId);

        (ProposalGenerationResult second, RiaProposal? proposal) = await GenerateAsync(accountId);

        first.Success.ShouldBeTrue();
        second.Success.ShouldBeFalse();
        proposal.ShouldBeNull();
        second.Error!.ShouldContain($"Proposal {first.ProposalId}");
    }

    [Fact]
    public async Task Account_without_a_model_or_value_gets_a_clear_error()
    {
        int empty = _fixture.SeedAccount(ExecutionFixture.Balanced(), spot: new Dictionary<string, decimal>());

        (ProposalGenerationResult result, _) = await GenerateAsync(empty);

        result.Success.ShouldBeFalse();
        result.Error!.ShouldContain("NAV is zero");
    }

    [Fact]
    public async Task Liquidation_sells_everything_to_cash()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            spot: new Dictionary<string, decimal> { ["USDT"] = 1_000m, ["BTC"] = 0.1m, ["SOL"] = 10m }
        );

        (ProposalGenerationResult result, RiaProposal? proposal) = await GenerateAsync(accountId, kind: ProposalKind.Liquidation);

        result.Success.ShouldBeTrue(result.Error);
        proposal!.Kind.ShouldBe(ProposalKind.Liquidation);
        proposal.Orders.ShouldAllBe(o => o.Side == RiaOrderSide.Sell);
        proposal.Orders.Select(o => (o.BaseAsset, o.Quantity)).ShouldBe([("BTC", 0.1m), ("SOL", 10m)], ignoreOrder: true);
    }

    [Fact]
    public async Task Rebalance_not_due_is_flagged_but_not_blocking()
    {
        _fixture.RebalanceDue = false;
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());

        (ProposalGenerationResult result, _) = await GenerateAsync(accountId);

        result.Success.ShouldBeTrue(result.Error);
        PreTradeCheckResult check = result.Checks.Single(c => c.Code == CheckCodes.RebalanceDue);
        check.Passed.ShouldBeFalse();
        check.Blocking.ShouldBeFalse();
    }

    [Fact]
    public async Task Rebalance_clock_only_counts_executions_under_the_current_subscription()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        List<AccountState> States() => _fixture.Engine.ReceivedCalls().Select(c => (AccountState)c.GetArguments()[2]!).ToList();
        await using (RiaDbContext db = _fixture.NewDb())
        {
            // Executed under the previous model, before this subscription started.
            db.Proposals.Add(new RiaProposal { AccountId = accountId, Status = ProposalStatus.Completed, CreatedAt = DateTime.UtcNow.AddHours(-2), CompletedAt = DateTime.UtcNow.AddHours(-1) });
            await db.SaveChangesAsync();
        }

        (ProposalGenerationResult first, _) = await GenerateAsync(accountId);
        first.Success.ShouldBeTrue(first.Error);
        States().Single().LastRebalanceAt.ShouldBeNull();

        await using (RiaDbContext db = _fixture.NewDb())
        {
            (await db.Proposals.SingleAsync(p => p.Id == first.ProposalId)).Status = ProposalStatus.Cancelled; // one open proposal per account
            db.Proposals.Add(new RiaProposal { AccountId = accountId, Status = ProposalStatus.Completed, CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        _fixture.Engine.ClearReceivedCalls();
        (ProposalGenerationResult second, _) = await GenerateAsync(accountId);
        second.Error?.ShouldNotContain("unexpectedly");
        States().Single().LastRebalanceAt.ShouldNotBeNull();
    }
}
