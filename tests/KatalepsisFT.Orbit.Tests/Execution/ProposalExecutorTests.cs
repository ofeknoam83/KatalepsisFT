// Copied from Katalepsis Horizen.Ria.Tests/Execution/ProposalExecutorTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

public sealed class ProposalExecutorTests : IDisposable
{
    private readonly ExecutionFixture _fixture = new();

    public ProposalExecutorTests()
    {
        // Live/testnet children are polled until filled (no waiting in tests).
        _fixture.Timings = new ExecutionTimings
        {
            ChildOrderTimeout = TimeSpan.FromMinutes(1),
            StatusPollInterval = TimeSpan.Zero,
            RetryDelay = TimeSpan.Zero,
            SpreadSlicesOverTwapWindow = false,
            ValuationStartDelay = TimeSpan.Zero,
            PausePollInterval = TimeSpan.Zero,
        };
    }

    /// <summary>Sets execution parameters on the BTC parent order, as the trader would before approval.</summary>
    private async Task SetBtcExecutionAsync(int proposalId, Action<RiaProposalOrder> set)
    {
        await using RiaDbContext db = _fixture.NewDb();
        RiaProposalOrder btc = await db.ProposalOrders.SingleAsync(o => o.ProposalId == proposalId && o.BaseAsset == "BTC");
        set(btc);
        await db.SaveChangesAsync();
    }

    /// <summary>Fills every order at once at its limit price (or the reference price for a market order) and records the requests.</summary>
    private static List<VenueOrderRequest> FillAtOnce(IVenueGateway gateway)
    {
        var requests = new List<VenueOrderRequest>();
        gateway
            .PlaceOrderAsync(Arg.Do<VenueOrderRequest>(requests.Add), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                VenueOrderRequest request = ci.Arg<VenueOrderRequest>();
                return new VenueOrderResult
                {
                    Success = true,
                    VenueOrderId = "V-" + request.ClientOrderId,
                    Status = RiaOrderStatus.Filled,
                    FilledQuantity = request.Quantity,
                    AveragePrice = request.LimitPrice ?? 50_000m,
                };
            });
        return requests;
    }

    public void Dispose() => _fixture.Dispose();

    private static readonly VenueHoldings TestnetCash = new() { SpotQuantities = new Dictionary<string, decimal> { ["USDT"] = 10_000m } };

    private async Task<int> ApprovedProposalAsync(int accountId, IVenueGatewayFactory? gateways = null)
    {
        await using RiaDbContext db = _fixture.NewDb();
        ProposalGenerationResult result = await _fixture
            .ProposalService(db, gateways ?? _fixture.PaperFactory(db))
            .GenerateAsync(accountId, ProposalKind.Rebalance, 1, CancellationToken.None);
        result.Success.ShouldBeTrue(result.Error);
        _fixture.Approve(result.ProposalId!.Value);
        return result.ProposalId.Value;
    }

    private async Task<(int ProposalId, IVenueGateway Gateway)> ApprovedTestnetProposalAsync()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced(), ExecutionMode.Testnet, wallets: [ExecutionFixture.Link(5, RiaMarketCodes.BinanceTestnet)]);
        IVenueGateway gateway = _fixture.VenueGateway(ExecutionMode.Testnet, TestnetCash);
        await using RiaDbContext db = _fixture.NewDb();
        int proposalId = await ApprovedProposalAsync(accountId, _fixture.Factory(db, testnet: gateway));
        return (proposalId, gateway);
    }

    /// <summary>Orders are accepted as working and reported filled at their limit price on the next status call.</summary>
    private static void FillOnStatus(IVenueGateway gateway)
    {
        gateway
            .PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci => new VenueOrderResult
            {
                Success = true,
                VenueOrderId = "V-" + ci.Arg<VenueOrderRequest>().ClientOrderId,
                Status = RiaOrderStatus.Working,
            });
        gateway
            .GetOrderStatusAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => new VenueOrderResult
            {
                Success = true,
                VenueOrderId = ci.ArgAt<string>(1),
                Status = RiaOrderStatus.Filled,
                FilledQuantity = ci.Arg<VenueOrderRequest>().Quantity,
                AveragePrice = ci.Arg<VenueOrderRequest>().LimitPrice ?? 0m,
                Fee = 0.5m,
                FeeAsset = "USDT",
            });
        gateway.CancelOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
    }

    private async Task<ProposalStatus?> ExecuteAsync(int proposalId, IVenueGateway? testnet = null)
    {
        await using RiaDbContext db = _fixture.NewDb();
        return await _fixture.Executor(db, _fixture.Factory(db, testnet: testnet)).ExecuteAsync(proposalId, CancellationToken.None);
    }

    private async Task<RiaProposal> LoadAsync(int proposalId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        return await db
            .Proposals.Include(p => p.Orders)
            .ThenInclude(o => o.ChildOrders)
            .ThenInclude(c => c.Fills)
            .AsSplitQuery()
            .SingleAsync(p => p.Id == proposalId);
    }

    [Fact]
    public async Task Paper_proposal_executes_to_completed_and_updates_paper_holdings()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        int proposalId = await ApprovedProposalAsync(accountId);

        ProposalStatus? status = await ExecuteAsync(proposalId);

        status.ShouldBe(ProposalStatus.Completed);
        RiaProposal proposal = await LoadAsync(proposalId);
        proposal.Status.ShouldBe(ProposalStatus.Completed);
        proposal.StartedAt.ShouldNotBeNull();
        proposal.CompletedAt.ShouldNotBeNull();
        proposal.Error.ShouldBeNull();
        foreach (RiaProposalOrder parent in proposal.Orders)
        {
            parent.Status.ShouldBe(RiaOrderStatus.Filled);
            parent.FilledQuantity.ShouldBe(parent.Quantity);
            parent.AveragePrice.ShouldBe(parent.ReferencePrice * 1.001m, 0.0001m); // 10 bps paper cost
            parent.ChildOrders.ShouldNotBeEmpty();
            parent.ChildOrders.Sum(c => c.FilledQuantity).ShouldBe(parent.Quantity);
            parent.ChildOrders.SelectMany(c => c.Fills).Sum(f => f.Quantity).ShouldBe(parent.Quantity);
            parent
                .ChildOrders.OrderBy(c => c.Id)
                .Select(c => c.ClientOrderId)
                .ShouldBe(Enumerable.Range(1, parent.ChildOrders.Count).Select(n => $"RIA-{parent.Id}-{n}"));
            parent.ChildOrders.ShouldAllBe(c => c.Status == RiaOrderStatus.Filled && c.VenueOrderId!.StartsWith("PAPER-"));
        }

        await using RiaDbContext db = _fixture.NewDb();
        Dictionary<string, decimal> holdings = await db
            .PaperHoldings.Where(h => h.AccountId == accountId && h.Instrument == InstrumentType.Spot)
            .ToDictionaryAsync(h => h.Symbol, h => h.Quantity);
        holdings["BTC"].ShouldBe(0.1m);
        holdings["ETH"].ShouldBe(1.2m);
        holdings["USDT"].ShouldBe(10_000m - 8_000m * 1.001m, 0.000001m);
        (await db.AuditEvents.Where(a => a.SubjectId == proposalId).Select(a => a.Type).ToListAsync()).ShouldBe(
            ["ProposalGenerated", "ExecutionStarted", "ExecutionFinished"],
            ignoreOrder: true
        );
    }

    [Fact]
    public async Task Paper_books_spot_perp_and_covered_option_positions()
    {
        const string call = "BTC-27NOV26-55000-C";
        var expiry = new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
        _fixture.Market = new KatalepsisFT.Orbit.Engine.MarketSnapshot
        {
            AsOf = _fixture.Market.AsOf,
            Prices = _fixture.Market.Prices,
            OptionChain = [new KatalepsisFT.Orbit.Engine.OptionQuote(call, "BTC", OptionRight.Call, 55_000m, expiry, 900m, 0.5m, 0.3m, 880m, 920m)],
        };
        _fixture.Legs.Add(new KatalepsisFT.Orbit.Engine.OptionLegTarget("BTC", OptionRight.Call, 55_000m, expiry, -0.1m, call, "covered_call"));
        KatalepsisFT.Orbit.Engine.ModelDefinition definition = ExecutionFixture.Balanced();
        definition.Perp = new KatalepsisFT.Orbit.Engine.PerpSleeve { Mode = "basis", Assets = ["BTC"], HedgeRatio = 1m };
        definition.Options = new KatalepsisFT.Orbit.Engine.OptionSleeve { Strategy = "covered_call", Underlying = "BTC" };
        int accountId = _fixture.SeedAccount(definition, derivativesAllowed: true, optionsAllowed: true);
        int proposalId = await ApprovedProposalAsync(accountId);

        ProposalStatus? status = await ExecuteAsync(proposalId);

        status.ShouldBe(ProposalStatus.Completed);
        RiaProposal proposal = await LoadAsync(proposalId);
        proposal.Orders.OrderBy(o => o.Sequence).Select(o => o.Instrument).ShouldBe(
            [InstrumentType.Spot, InstrumentType.Spot, InstrumentType.Perp, InstrumentType.Option]
        );
        await using RiaDbContext db = _fixture.NewDb();
        List<RiaPaperHolding> holdings = await db.PaperHoldings.Where(h => h.AccountId == accountId).ToListAsync();
        holdings.Single(h => h.Instrument == InstrumentType.Spot && h.Symbol == "BTC").Quantity.ShouldBe(0.1m);
        RiaPaperHolding perp = holdings.Single(h => h.Instrument == InstrumentType.Perp);
        perp.Symbol.ShouldBe("BTC");
        perp.Quantity.ShouldBe(-0.1m);
        perp.AverageCost.ShouldBe(50_000m * 0.999m, 0.0001m);
        RiaPaperHolding option = holdings.Single(h => h.Instrument == InstrumentType.Option);
        option.Symbol.ShouldBe(call);
        option.Quantity.ShouldBe(-0.1m);
        // Premium received for the sold call is booked to cash.
        holdings.Single(h => h.Symbol == "USDT").Quantity.ShouldBe(10_000m - 8_000m * 1.001m + 0.1m * 900m * 0.999m, 0.0001m);
    }

    [Fact]
    public async Task Running_a_finished_proposal_again_changes_nothing()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        int proposalId = await ApprovedProposalAsync(accountId);
        await ExecuteAsync(proposalId);
        int children = (await LoadAsync(proposalId)).Orders.Sum(o => o.ChildOrders.Count);

        ProposalStatus? again = await ExecuteAsync(proposalId);

        again.ShouldBe(ProposalStatus.Completed);
        (await LoadAsync(proposalId)).Orders.Sum(o => o.ChildOrders.Count).ShouldBe(children);
    }

    [Fact]
    public async Task Pending_proposal_is_never_executed()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        await using RiaDbContext db = _fixture.NewDb();
        ProposalGenerationResult result = await _fixture.ProposalService(db).GenerateAsync(accountId, ProposalKind.Rebalance, 1, CancellationToken.None);

        ProposalStatus? status = await ExecuteAsync(result.ProposalId!.Value);

        status.ShouldBe(ProposalStatus.PendingApproval);
        (await LoadAsync(result.ProposalId.Value)).Orders.ShouldAllBe(o => o.ChildOrders.Count == 0);
    }

    [Fact]
    public async Task Testnet_children_are_limit_orders_at_mid_within_the_spread_with_RIA_ids()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        FillOnStatus(gateway);
        var requests = new List<VenueOrderRequest>();
        gateway.When(g => g.PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())).Do(ci => requests.Add(ci.Arg<VenueOrderRequest>()));

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.Completed);
        requests.ShouldNotBeEmpty();
        requests.ShouldAllBe(r => r.Mode == ExecutionMode.Testnet && r.WalletId == 5 && r.ClientOrderId.StartsWith("RIA-"));
        requests.Select(r => r.ClientOrderId).Distinct().Count().ShouldBe(requests.Count);
        // Buy limit: mid + 5 bps, never above the ask (mid ± 2 bps here).
        requests.Where(r => r.BaseAsset == "BTC").ShouldAllBe(r => r.LimitPrice == 50_010m && r.Side == RiaOrderSide.Buy);
        RiaProposal proposal = await LoadAsync(proposalId);
        RiaProposalOrder btc = proposal.Orders.Single(o => o.BaseAsset == "BTC");
        btc.FilledQuantity.ShouldBe(0.1m);
        btc.FeesUsd.ShouldBeGreaterThan(0m);
        btc.ChildOrders.Count.ShouldBeGreaterThan(1); // TWAP slices
    }

    [Fact]
    public async Task Restart_reconciles_a_working_child_instead_of_placing_again()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        FillOnStatus(gateway);
        int btcParentId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            // State left by a crash: Executing, every parent with one working child of its full size on the venue.
            RiaProposal proposal = await db.Proposals.Include(p => p.Orders).SingleAsync(p => p.Id == proposalId);
            proposal.Status = ProposalStatus.Executing;
            foreach (RiaProposalOrder parent in proposal.Orders)
            {
                parent.Status = RiaOrderStatus.Working;
                parent.ChildOrders.Add(
                    new RiaOrder
                    {
                        ClientOrderId = RiaClientOrderIds.For(parent.Id, 1),
                        VenueOrderId = $"V-{parent.Id}",
                        Quantity = parent.Quantity,
                        LimitPrice = parent.ReferencePrice,
                        Status = RiaOrderStatus.Working,
                        PlacedAt = DateTime.UtcNow,
                    }
                );
            }

            btcParentId = proposal.Orders.Single(o => o.BaseAsset == "BTC").Id;
            await db.SaveChangesAsync();
        }

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.Completed);
        await gateway.DidNotReceive().PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>());
        await gateway.Received().GetOrderStatusAsync(Arg.Any<VenueOrderRequest>(), $"V-{btcParentId}", Arg.Any<CancellationToken>());
        RiaProposal after = await LoadAsync(proposalId);
        after.Orders.ShouldAllBe(o => o.Status == RiaOrderStatus.Filled && o.ChildOrders.Count == 1 && o.ChildOrders.Single().Fills.Count == 1);
    }

    [Fact]
    public async Task Restart_with_a_child_that_may_have_been_sent_stops_for_verification()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        FillOnStatus(gateway);
        await using (RiaDbContext db = _fixture.NewDb())
        {
            RiaProposal proposal = await db.Proposals.Include(p => p.Orders).SingleAsync(p => p.Id == proposalId);
            proposal.Status = ProposalStatus.Executing;
            RiaProposalOrder first = proposal.Orders.OrderBy(o => o.Sequence).First();
            first.Status = RiaOrderStatus.Working;
            first.ChildOrders.Add(
                new RiaOrder
                {
                    ClientOrderId = RiaClientOrderIds.For(first.Id, 1),
                    Quantity = first.Quantity,
                    Status = RiaOrderStatus.Pending, // saved, crash before the venue answered
                    PlacedAt = DateTime.UtcNow,
                }
            );
            await db.SaveChangesAsync();
        }

        gateway
            .GetOrderStatusAsync(Arg.Any<VenueOrderRequest>(), string.Empty, Arg.Any<CancellationToken>())
            .Returns(new VenueOrderResult { Success = false, Status = RiaOrderStatus.Rejected, Error = "No venue order id." });

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.Failed);
        await gateway.DidNotReceive().PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>());
        RiaProposal after = await LoadAsync(proposalId);
        after.Error!.ShouldContain("verify on the venue");
        after.Orders.SelectMany(o => o.ChildOrders).Single().Status.ShouldBe(RiaOrderStatus.Failed);
    }

    [Fact]
    public async Task Module_halt_during_execution_cancels_the_open_child_and_halts_the_proposal()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        bool cancelled = false;
        gateway
            .PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                // Someone halts the module while the first order works on the venue.
                using RiaDbContext other = _fixture.NewDb();
                other.Halts.Add(new RiaHalt { Scope = HaltScope.Module, Reason = "incident", CreatedAt = DateTime.UtcNow, CreatedByUserId = 9 });
                other.SaveChanges();
                return new VenueOrderResult { Success = true, VenueOrderId = "V1", Status = RiaOrderStatus.Working };
            });
        gateway
            .GetOrderStatusAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new VenueOrderResult { Success = true, VenueOrderId = "V1", Status = cancelled ? RiaOrderStatus.Cancelled : RiaOrderStatus.Working });
        gateway
            .CancelOrderAsync(Arg.Any<VenueOrderRequest>(), "V1", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancelled = true;
                return true;
            });

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.Halted);
        await gateway.Received(1).PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>());
        await gateway.Received().CancelOrderAsync(Arg.Any<VenueOrderRequest>(), "V1", Arg.Any<CancellationToken>());
        RiaProposal after = await LoadAsync(proposalId);
        after.Orders.ShouldAllBe(o => o.Status == RiaOrderStatus.Cancelled);
        after.Orders.SelectMany(o => o.ChildOrders).Single().Status.ShouldBe(RiaOrderStatus.Cancelled);
    }

    [Fact]
    public async Task Approved_proposal_of_a_halted_account_is_halted_without_trading()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        int proposalId = await ApprovedProposalAsync(accountId);
        await using (RiaDbContext db = _fixture.NewDb())
        {
            await _fixture.Control(db).HaltAsync(HaltScope.Account, accountId, "client asked", 1, CancellationToken.None);
        }

        ProposalStatus? status = await ExecuteAsync(proposalId);

        status.ShouldBe(ProposalStatus.Halted);
        await using RiaDbContext read = _fixture.NewDb();
        (await read.Orders.CountAsync()).ShouldBe(0);
        (await read.PaperHoldings.SingleAsync(h => h.AccountId == accountId)).Quantity.ShouldBe(10_000m);
    }

    [Fact]
    public async Task Wallet_taken_by_a_bot_after_approval_stops_execution_before_any_order()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        FillOnStatus(gateway);
        _fixture.Wallets.GetActiveUsageAsync(5, Arg.Any<CancellationToken>()).Returns("Fix balance operation #77");

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.Failed);
        await gateway.DidNotReceive().PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>());
        RiaProposal after = await LoadAsync(proposalId);
        after.Error!.ShouldContain(CheckCodes.WalletFree);
        after.Orders.ShouldAllBe(o => o.Status == RiaOrderStatus.Cancelled);
    }

    [Fact]
    public async Task Wallet_linked_after_a_paper_proposal_was_approved_stops_execution_before_any_fill()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        int proposalId = await ApprovedProposalAsync(accountId);
        await using (RiaDbContext db = _fixture.NewDb())
        {
            RiaAccount account = await db.Accounts.SingleAsync(a => a.Id == accountId);
            account.Wallets.Add(ExecutionFixture.Link(5, RiaMarketCodes.BinanceTestnet));
            await db.SaveChangesAsync();
        }

        ProposalStatus? status = await ExecuteAsync(proposalId);

        status.ShouldBe(ProposalStatus.Failed);
        RiaProposal after = await LoadAsync(proposalId);
        after.Error!.ShouldContain("Testnet or Live");
        after.Orders.ShouldAllBe(o => o.FilledQuantity == 0);
        await using RiaDbContext check = _fixture.NewDb();
        (await check.PaperHoldings.Where(h => h.AccountId == accountId && h.Symbol == "BTC").ToListAsync()).Sum(h => h.Quantity).ShouldBe(0m);
    }

    [Fact]
    public async Task Account_cap_lowered_after_approval_stops_execution()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        FillOnStatus(gateway);
        await using (RiaDbContext db = _fixture.NewDb())
        {
            RiaAccount account = await db.Accounts.SingleAsync();
            account.MaxOrderUsd = 100m;
            await db.SaveChangesAsync();
        }

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.Failed);
        (await LoadAsync(proposalId)).Error!.ShouldContain(CheckCodes.MaxOrder);
        await gateway.DidNotReceive().PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Price_collar_stops_when_the_market_moved_too_far()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced(), ExecutionMode.Testnet, wallets: [ExecutionFixture.Link(5, RiaMarketCodes.BinanceTestnet)]);
        int proposalId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            proposalId = await ApprovedProposalAsync(accountId, _fixture.Factory(db, testnet: _fixture.VenueGateway(ExecutionMode.Testnet, TestnetCash)));
        }

        IVenueGateway moved = _fixture.VenueGateway(ExecutionMode.Testnet, TestnetCash, priceMove: 1.10m);
        FillOnStatus(moved);

        ProposalStatus? status = await ExecuteAsync(proposalId, moved);

        status.ShouldBe(ProposalStatus.Failed);
        (await LoadAsync(proposalId)).Error!.ShouldContain("Price collar");
        await moved.DidNotReceive().PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Placement_with_an_unknown_outcome_is_never_resent()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        gateway.PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new HttpRequestException("timeout"));

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.Failed);
        await gateway.Received(1).PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>());
        RiaOrder child = (await LoadAsync(proposalId)).Orders.SelectMany(o => o.ChildOrders).Single();
        child.Status.ShouldBe(RiaOrderStatus.Failed);
        child.Error!.ShouldContain("verify on the venue");
    }

    [Fact]
    public async Task Venue_rejections_stop_a_parent_after_repeated_failures_and_the_proposal_fails()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        gateway
            .PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new VenueOrderResult { Success = false, Status = RiaOrderStatus.Rejected, Error = "Insufficient balance" });

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.Failed);
        RiaProposal after = await LoadAsync(proposalId);
        after.Orders.ShouldAllBe(o => o.Status == RiaOrderStatus.Failed && o.ChildOrders.Count == 3);
        after.Error!.ShouldContain("Insufficient balance");
    }

    [Fact]
    public async Task Error_answer_to_a_placement_is_treated_as_unknown_and_never_resent()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        gateway
            .PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new VenueOrderResult { Success = false, Status = RiaOrderStatus.Failed, Error = $"{VenueErrors.OutcomeUnknown} -1007, timeout" });

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.Failed);
        await gateway.Received(1).PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>());
        RiaOrder child = (await LoadAsync(proposalId)).Orders.SelectMany(o => o.ChildOrders).Single();
        child.Status.ShouldBe(RiaOrderStatus.Failed);
        child.Error!.ShouldContain("verify on the venue");
    }

    [Fact]
    public async Task Perp_leg_is_not_executed_when_its_spot_leg_did_not_fill()
    {
        KatalepsisFT.Orbit.Engine.ModelDefinition definition = ExecutionFixture.Balanced();
        definition.Perp = new KatalepsisFT.Orbit.Engine.PerpSleeve { Mode = "basis", Assets = ["BTC"], HedgeRatio = 1m };
        int accountId = _fixture.SeedAccount(
            definition,
            ExecutionMode.Testnet,
            derivativesAllowed: true,
            wallets: [ExecutionFixture.Link(5, RiaMarketCodes.BinanceTestnet), ExecutionFixture.Link(6, RiaMarketCodes.BinanceTestnet, WalletRole.Perp)]
        );
        IVenueGateway gateway = _fixture.VenueGateway(ExecutionMode.Testnet, TestnetCash);
        int proposalId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            proposalId = await ApprovedProposalAsync(accountId, _fixture.Factory(db, testnet: gateway));
        }

        (await LoadAsync(proposalId)).Orders.ShouldContain(o => o.Instrument == InstrumentType.Perp);
        gateway
            .PlaceOrderAsync(Arg.Is<VenueOrderRequest>(r => r.Instrument == InstrumentType.Spot), Arg.Any<CancellationToken>())
            .Returns(new VenueOrderResult { Success = false, Status = RiaOrderStatus.Rejected, Error = $"{VenueErrors.BelowMinimum} lot size" });

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldNotBe(ProposalStatus.Completed);
        await gateway.DidNotReceive().PlaceOrderAsync(Arg.Is<VenueOrderRequest>(r => r.Instrument == InstrumentType.Perp), Arg.Any<CancellationToken>());
        (await LoadAsync(proposalId)).Error!.ShouldContain("perp and option legs were not executed");
    }

    /// <summary>Fills what the venue lot size allows (3 decimals) and refuses the rest as below minimum, like the real gateway.</summary>
    private static void FillToLotSize(IVenueGateway gateway, int decimals = 3)
    {
        gateway
            .PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                VenueOrderRequest request = ci.Arg<VenueOrderRequest>();
                decimal lot = Math.Round(request.Quantity, decimals, MidpointRounding.ToZero);
                return lot <= 0m
                    ? new VenueOrderResult { Success = false, Status = RiaOrderStatus.Rejected, Error = $"{VenueErrors.BelowMinimum} lot size" }
                    : new VenueOrderResult
                    {
                        Success = true,
                        VenueOrderId = "V-" + request.ClientOrderId,
                        Status = RiaOrderStatus.Filled,
                        FilledQuantity = lot,
                        AveragePrice = request.LimitPrice ?? 0m,
                    };
            });
    }

    [Fact]
    public async Task Lot_size_residual_of_a_slice_joins_the_next_slice_and_the_parent_ends_filled()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        FillToLotSize(gateway);

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.Completed);
        RiaProposal after = await LoadAsync(proposalId);
        RiaProposalOrder btc = after.Orders.Single(o => o.BaseAsset == "BTC");
        btc.Status.ShouldBe(RiaOrderStatus.Filled);
        btc.FilledQuantity.ShouldBeGreaterThanOrEqualTo(btc.Quantity - 0.001m); // only the last sub-lot residual is left
        btc.ChildOrders.Count(c => c.Status == RiaOrderStatus.Filled).ShouldBeGreaterThan(1);
    }

    [Fact]
    public async Task Resume_does_not_run_derivative_legs_after_a_spot_leg_that_ended_partially_filled()
    {
        KatalepsisFT.Orbit.Engine.ModelDefinition definition = ExecutionFixture.Balanced();
        definition.Perp = new KatalepsisFT.Orbit.Engine.PerpSleeve { Mode = "basis", Assets = ["BTC"], HedgeRatio = 1m };
        int accountId = _fixture.SeedAccount(
            definition,
            ExecutionMode.Testnet,
            derivativesAllowed: true,
            wallets: [ExecutionFixture.Link(5, RiaMarketCodes.BinanceTestnet), ExecutionFixture.Link(6, RiaMarketCodes.BinanceTestnet, WalletRole.Perp)]
        );
        IVenueGateway gateway = _fixture.VenueGateway(ExecutionMode.Testnet, TestnetCash);
        int proposalId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            proposalId = await ApprovedProposalAsync(accountId, _fixture.Factory(db, testnet: gateway));
            // State after a crash in FinishAsync: the spot parents are final and one did not fill completely.
            RiaProposal proposal = await db.Proposals.Include(p => p.Orders).SingleAsync(p => p.Id == proposalId);
            proposal.Status = ProposalStatus.Executing;
            foreach (RiaProposalOrder spot in proposal.Orders.Where(o => o.Instrument == InstrumentType.Spot))
            {
                spot.Status = RiaOrderStatus.PartiallyFilled;
                spot.FilledQuantity = spot.Quantity / 2;
            }

            await db.SaveChangesAsync();
        }

        FillOnStatus(gateway);
        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.PartiallyCompleted);
        await gateway.DidNotReceive().PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>());
        (await LoadAsync(proposalId)).Error!.ShouldContain("perp and option legs were not executed");
    }

    [Fact]
    public async Task Finished_proposal_with_a_child_still_open_on_the_venue_is_reconciled_on_a_later_run()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        int parentId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            // Left by a cancel that could not be confirmed: the proposal ended, the child is still Working with a venue id.
            RiaProposal proposal = await db.Proposals.Include(p => p.Orders).SingleAsync(p => p.Id == proposalId);
            proposal.Status = ProposalStatus.PartiallyCompleted;
            RiaProposalOrder parent = proposal.Orders.OrderBy(o => o.Sequence).First();
            parentId = parent.Id;
            parent.Status = RiaOrderStatus.Failed;
            parent.ChildOrders.Add(
                new RiaOrder
                {
                    ClientOrderId = RiaClientOrderIds.For(parent.Id, 1),
                    VenueOrderId = "V-open",
                    Quantity = parent.Quantity,
                    LimitPrice = parent.ReferencePrice,
                    Status = RiaOrderStatus.Working,
                    PlacedAt = DateTime.UtcNow,
                }
            );
            await db.SaveChangesAsync();
        }

        FillOnStatus(gateway); // the venue meanwhile filled it

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.PartiallyCompleted);
        await gateway.DidNotReceive().PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>());
        RiaProposalOrder after = (await LoadAsync(proposalId)).Orders.Single(o => o.Id == parentId);
        RiaOrder child = after.ChildOrders.Single();
        child.Status.ShouldBe(RiaOrderStatus.Filled);
        child.Fills.Single().Quantity.ShouldBe(after.Quantity);
        after.FilledQuantity.ShouldBe(after.Quantity);
        ProposalExecutor.HasOpenVenueChildren(await LoadAsync(proposalId)).ShouldBeFalse();
    }

    [Fact]
    public async Task Approved_proposal_built_before_another_one_executed_is_superseded_not_executed()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        int first = await ApprovedProposalAsync(accountId);
        (await ExecuteAsync(first)).ShouldBe(ProposalStatus.Completed);
        // The market moved, so a second rebalance has orders.
        _fixture.Market = new KatalepsisFT.Orbit.Engine.MarketSnapshot
        {
            AsOf = _fixture.Market.AsOf,
            Prices = new Dictionary<string, decimal>(_fixture.Market.Prices) { ["BTC"] = 60_000m },
        };
        int second = await ApprovedProposalAsync(accountId);
        await using (RiaDbContext db = _fixture.NewDb())
        {
            // Built from holdings older than the first proposal's execution (e.g. generated concurrently).
            RiaProposal proposal = await db.Proposals.SingleAsync(p => p.Id == second);
            proposal.CreatedAt = DateTime.UtcNow.AddHours(-1);
            await db.SaveChangesAsync();
        }

        ProposalStatus? status = await ExecuteAsync(second);

        status.ShouldBe(ProposalStatus.Failed);
        RiaProposal after = await LoadAsync(second);
        after.Error!.ShouldContain("stale");
        after.Orders.ShouldAllBe(o => o.ChildOrders.Count == 0);
    }

    [Fact]
    public async Task Accepted_order_that_ends_at_once_without_a_fill_counts_as_a_failure()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        gateway
            .PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci => new VenueOrderResult { Success = true, VenueOrderId = "V-" + ci.Arg<VenueOrderRequest>().ClientOrderId, Status = RiaOrderStatus.Cancelled });

        ProposalStatus? status = await ExecuteAsync(proposalId, gateway);

        status.ShouldBe(ProposalStatus.Failed);
        // MaxConsecutiveFailures (3) per parent, two parents: never the slices × 4 + 4 re-placements of a "success".
        await gateway.Received(6).PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>());
        (await LoadAsync(proposalId)).Orders.ShouldAllBe(o => o.Status == RiaOrderStatus.Failed);
    }

    // ---------------------------------------------------------------- per-order execution parameters

    [Fact]
    public async Task Market_style_order_is_sent_without_a_limit_price()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        await SetBtcExecutionAsync(proposalId, o => o.Style = ExecutionStyle.Market);
        List<VenueOrderRequest> requests = FillAtOnce(gateway);

        (await ExecuteAsync(proposalId, gateway)).ShouldBe(ProposalStatus.Completed);

        requests.Where(r => r.BaseAsset == "BTC").ShouldNotBeEmpty();
        requests.Where(r => r.BaseAsset == "BTC").ShouldAllBe(r => r.LimitPrice == null);
        requests.Where(r => r.BaseAsset == "ETH").ShouldAllBe(r => r.LimitPrice != null);
    }

    [Fact]
    public async Task Limit_style_order_keeps_the_traders_price_on_every_child()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        await SetBtcExecutionAsync(proposalId, o =>
        {
            o.Style = ExecutionStyle.Limit;
            o.LimitPrice = 49_000m;
        });
        List<VenueOrderRequest> requests = FillAtOnce(gateway);

        (await ExecuteAsync(proposalId, gateway)).ShouldBe(ProposalStatus.Completed);

        requests.Where(r => r.BaseAsset == "BTC").Count().ShouldBeGreaterThan(1);
        requests.Where(r => r.BaseAsset == "BTC").ShouldAllBe(r => r.LimitPrice == 49_000m);
    }

    [Fact]
    public async Task Taker_pricing_crosses_the_spread_on_the_first_attempt()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        await SetBtcExecutionAsync(proposalId, o => o.Pricing = PricingMode.Taker);
        // A 1 % spread, wider than the 5 bps maker offset, so maker and taker prices differ.
        ((IVenueQuoteSource)gateway)
            .GetQuoteAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                decimal mid = _fixture.Market.Prices[ci.Arg<VenueOrderRequest>().BaseAsset];
                return new VenueQuote(mid * 0.995m, mid * 1.005m);
            });
        List<VenueOrderRequest> requests = FillAtOnce(gateway);

        await ExecuteAsync(proposalId, gateway);

        requests.First(r => r.BaseAsset == "BTC").LimitPrice!.Value.ShouldBe(50_000m * 1.005m, 0.0001m); // taker: at the ask
        requests.First(r => r.BaseAsset == "ETH").LimitPrice!.Value.ShouldBe(2_500m * 1.0005m, 0.0001m); // maker: mid + 5 bps, inside the spread
    }

    [Fact]
    public async Task Slice_quantity_bounds_change_the_number_of_child_orders()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        await SetBtcExecutionAsync(proposalId, o => o.SliceMaxQuantity = 0.01m); // 0.1 BTC → at least 10 slices (default plan: 6)
        List<VenueOrderRequest> requests = FillAtOnce(gateway);

        (await ExecuteAsync(proposalId, gateway)).ShouldBe(ProposalStatus.Completed);

        List<VenueOrderRequest> btc = requests.Where(r => r.BaseAsset == "BTC").ToList();
        btc.Count.ShouldBeGreaterThanOrEqualTo(10);
        btc.ShouldAllBe(r => r.Quantity <= 0.01m);

        (int second, IVenueGateway other) = await ApprovedTestnetProposalAsync();
        await SetBtcExecutionAsync(second, o => o.SliceMinQuantity = 0.05m); // at most 2 slices
        List<VenueOrderRequest> few = FillAtOnce(other);
        (await ExecuteAsync(second, other)).ShouldBe(ProposalStatus.Completed);
        few.Count(r => r.BaseAsset == "BTC").ShouldBeLessThanOrEqualTo(2);
    }

    [Fact]
    public async Task Pause_price_holds_the_order_until_the_quote_returns_and_max_pauses_stops_it()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        await SetBtcExecutionAsync(proposalId, o => o.PausePrice = 50_500m); // buy: pause while mid is above
        int quotes = 0;
        ((IVenueQuoteSource)gateway)
            .GetQuoteAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                decimal mid = ci.Arg<VenueOrderRequest>().BaseAsset == "BTC" && ++quotes <= 3 ? 51_000m : ci.Arg<VenueOrderRequest>().BaseAsset == "BTC" ? 50_000m : 2_500m;
                return new VenueQuote(mid * 0.9998m, mid * 1.0002m);
            });
        List<VenueOrderRequest> requests = FillAtOnce(gateway);

        (await ExecuteAsync(proposalId, gateway)).ShouldBe(ProposalStatus.Completed);

        // Quoted above the pause price three times (one pause episode), then placed at the returned price.
        quotes.ShouldBeGreaterThan(3);
        requests.Where(r => r.BaseAsset == "BTC").ShouldAllBe(r => r.LimitPrice < 50_500m);

        (int second, IVenueGateway other) = await ApprovedTestnetProposalAsync();
        await SetBtcExecutionAsync(second, o =>
        {
            o.PausePrice = 50_500m;
            o.MaxPauses = 0; // never pause: stop the first time the price is beyond
        });
        ((IVenueQuoteSource)other)
            .GetQuoteAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<VenueOrderRequest>().BaseAsset == "BTC" ? new VenueQuote(50_990m, 51_010m) : new VenueQuote(2_499.5m, 2_500.5m));
        List<VenueOrderRequest> none = FillAtOnce(other);

        ProposalStatus? status = await ExecuteAsync(second, other);

        none.ShouldNotContain(r => r.BaseAsset == "BTC");
        status.ShouldNotBe(ProposalStatus.Completed);
        (await LoadAsync(second)).Error!.ShouldContain("pause price");
    }

    // ---------------------------------------------------------------- review follow-ups (PR 829)

    [Fact]
    public async Task Halted_proposal_with_fills_supersedes_an_older_approved_proposal()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        int first = await ApprovedProposalAsync(accountId);
        (await ExecuteAsync(first)).ShouldBe(ProposalStatus.Completed);
        _fixture.Market = new KatalepsisFT.Orbit.Engine.MarketSnapshot
        {
            AsOf = _fixture.Market.AsOf,
            Prices = new Dictionary<string, decimal>(_fixture.Market.Prices) { ["BTC"] = 60_000m },
        };
        int second = await ApprovedProposalAsync(accountId);
        await using (RiaDbContext db = _fixture.NewDb())
        {
            // The first one was halted after its fills changed the holdings; the second was built before that.
            (await db.Proposals.SingleAsync(p => p.Id == first)).Status = ProposalStatus.Halted;
            (await db.Proposals.SingleAsync(p => p.Id == second)).CreatedAt = DateTime.UtcNow.AddHours(-1);
            await db.SaveChangesAsync();
        }

        (await ExecuteAsync(second)).ShouldBe(ProposalStatus.Failed);

        RiaProposal after = await LoadAsync(second);
        after.Error!.ShouldContain("stale");
        after.Orders.ShouldAllBe(o => o.ChildOrders.Count == 0);
    }

    [Fact]
    public async Task Approved_proposal_fails_at_the_claim_when_the_account_left_its_model_after_approval()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        int proposalId = await ApprovedProposalAsync(accountId);
        await using (RiaDbContext db = _fixture.NewDb())
        {
            foreach (RiaSubscription subscription in db.Subscriptions.Where(s => s.AccountId == accountId))
            {
                subscription.EndedAt = DateTime.UtcNow;
            }

            await db.SaveChangesAsync();
        }

        (await ExecuteAsync(proposalId)).ShouldBe(ProposalStatus.Failed);

        RiaProposal after = await LoadAsync(proposalId);
        after.Error!.ShouldContain("changed its model");
        after.Orders.ShouldAllBe(o => o.ChildOrders.Count == 0);
    }

    [Fact]
    public async Task Slice_maximum_bounds_every_child_even_when_lot_size_residuals_carry_over()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        // 0.1 BTC in 9 slices of 0.0111; the 3-decimal lot leaves 0.0001 per slice that the last slice would have to absorb.
        await SetBtcExecutionAsync(proposalId, o => o.SliceMaxQuantity = 0.0115m);
        FillToLotSize(gateway);
        var requests = new List<VenueOrderRequest>();
        gateway.When(g => g.PlaceOrderAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())).Do(ci => requests.Add(ci.Arg<VenueOrderRequest>()));

        (await ExecuteAsync(proposalId, gateway)).ShouldBe(ProposalStatus.Completed);

        requests.Where(r => r.BaseAsset == "BTC").ShouldAllBe(r => r.Quantity <= 0.0115m);
    }

    [Fact]
    public async Task Wait_between_orders_also_paces_the_replacement_of_a_partially_filled_child()
    {
        (int proposalId, IVenueGateway gateway) = await ApprovedTestnetProposalAsync();
        await SetBtcExecutionAsync(proposalId, o =>
        {
            o.SliceMinQuantity = 0.1m; // one slice: the second child is a replacement, not a new slice
            o.WaitSecondsBetweenOrders = 1;
        });
        var placed = new List<(string Asset, DateTime At)>();
        gateway
            .PlaceOrderAsync(Arg.Do<VenueOrderRequest>(r => placed.Add((r.BaseAsset, DateTime.UtcNow))), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                VenueOrderRequest request = ci.Arg<VenueOrderRequest>();
                // The first BTC child ends with 60 % filled, so the rest is re-placed inside the same slice.
                bool firstBtc = request.BaseAsset == "BTC" && placed.Count(p => p.Asset == "BTC") == 1;
                return new VenueOrderResult
                {
                    Success = true,
                    VenueOrderId = "V-" + request.ClientOrderId,
                    Status = firstBtc ? RiaOrderStatus.Cancelled : RiaOrderStatus.Filled,
                    FilledQuantity = firstBtc ? Math.Round(request.Quantity * 0.6m, 8) : request.Quantity,
                    AveragePrice = request.LimitPrice ?? 50_000m,
                };
            });

        (await ExecuteAsync(proposalId, gateway)).ShouldBe(ProposalStatus.Completed);

        List<DateTime> btc = placed.Where(p => p.Asset == "BTC").Select(p => p.At).ToList();
        btc.Count.ShouldBe(2);
        (btc[1] - btc[0]).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(900));
    }
}
