// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Execution.Paper;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.Execution;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

/// <summary>A fully invested paper rebalance sizes its buys to the cash the sells bring in; prices that move before the fills can leave the last buy a few dollars short.</summary>
public class PaperCashShortfallTests : IDisposable
{
    private readonly ExecutionFixture _fixture = new();

    public PaperCashShortfallTests()
    {
        _fixture.Market = Market(50_000m, 2_500m, 150m);
    }

    public void Dispose() => _fixture.Dispose();

    private static MarketSnapshot Market(decimal btc, decimal eth, decimal sol) =>
        new()
        {
            AsOf = new DateTime(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc),
            Prices = new Dictionary<string, decimal> { ["BTC"] = btc, ["ETH"] = eth, ["SOL"] = sol, ["USDT"] = 1m, ["USDC"] = 1m },
        };

    private static ModelDefinition Definition() =>
        new()
        {
            Rule = ModelRules.Static,
            CashAsset = "USDT",
            Weights = new Dictionary<string, decimal> { ["BTC"] = 0.2m, ["ETH"] = 0.3m, ["SOL"] = 0.5m },
            Rebalance = new RebalancePolicy { Band = 0.02m, MinTradeUsd = 10m, TwapMinutes = 30 },
        };

    /// <summary>1,000,000 USD, all in BTC and ETH, no cash: the rebalance sells BTC and buys ETH and SOL.</summary>
    private async Task<int> ApprovedAsync()
    {
        int accountId = _fixture.SeedAccount(Definition(), cashAsset: "USDT", spot: new Dictionary<string, decimal> { ["BTC"] = 15m, ["ETH"] = 100m });
        await using RiaDbContext db = _fixture.NewDb();
        ProposalGenerationResult result = await _fixture.ProposalService(db).GenerateAsync(accountId, ProposalKind.Rebalance, 1, default);
        result.Success.ShouldBeTrue(result.Error);
        _fixture.Approve(result.ProposalId!.Value);
        return result.ProposalId.Value;
    }

    private async Task<ProposalStatus?> ExecuteAsync(int proposalId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        return await _fixture.Executor(db, _fixture.PaperFactory(db)).ExecuteAsync(proposalId, default);
    }

    private async Task<List<RiaProposalOrder>> OrdersAsync(int proposalId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        return await db.ProposalOrders.AsNoTracking().Include(o => o.ChildOrders).Where(o => o.ProposalId == proposalId).OrderBy(o => o.Sequence).ToListAsync();
    }

    private async Task<decimal> CashAsync(int proposalId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        int accountId = (await db.Proposals.SingleAsync(p => p.Id == proposalId)).AccountId;
        return await db.PaperHoldings.Where(h => h.AccountId == accountId && h.Symbol == "USDT").Select(h => h.Quantity).SingleAsync();
    }

    [Fact]
    public async Task The_premise_one_sell_and_two_buys()
    {
        int proposalId = await ApprovedAsync();

        (await OrdersAsync(proposalId)).Select(o => (o.Side, o.BaseAsset)).ShouldBe([(RiaOrderSide.Sell, "BTC"), (RiaOrderSide.Buy, "SOL"), (RiaOrderSide.Buy, "ETH")]);
    }

    [Fact]
    public async Task A_small_shortfall_on_the_last_buy_ends_filled_with_a_note_and_the_proposal_completes_without_retries()
    {
        int proposalId = await ApprovedAsync();
        _fixture.Market = Market(50_000m * 0.9995m, 2_500m, 150m); // the sale fetches 0.05% less: about 275 USD short of the buys, tolerance is 500

        ProposalStatus? status = await ExecuteAsync(proposalId);

        status.ShouldBe(ProposalStatus.Completed);
        List<RiaProposalOrder> orders = await OrdersAsync(proposalId);
        RiaProposalOrder last = orders.Single(o => o.BaseAsset == "ETH"); // the last buy (SOL goes first)
        last.Status.ShouldBe(RiaOrderStatus.Filled);
        last.FilledQuantity.ShouldBeGreaterThan(0m);
        last.FilledQuantity.ShouldBeLessThan(last.Quantity);
        last.Error.ShouldNotBeNull().ShouldStartWith($"Bought ");
        last.Error.ShouldContain("the cash from the sells came to");
        last.Error.ShouldEndWith("USD less than planned.");
        last.ChildOrders.Count(c => c.Status == RiaOrderStatus.Rejected).ShouldBe(1);
        last.ChildOrders.Single(c => c.Status == RiaOrderStatus.Rejected).Error.ShouldBe(PaperVenueGateway.OutOfCash);
        orders.Where(o => o.Id != last.Id).ShouldAllBe(o => o.Status == RiaOrderStatus.Filled && o.Error == null);
        decimal cash = await CashAsync(proposalId);
        cash.ShouldBeGreaterThanOrEqualTo(0m);
        cash.ShouldBeLessThan(1m);
    }

    [Fact]
    public async Task A_shortfall_above_the_tolerance_ends_partially_filled_and_the_proposal_partially_completed()
    {
        int proposalId = await ApprovedAsync();
        _fixture.Market = Market(50_000m * 0.998m, 2_500m, 150m); // about 1,100 USD short: more than 0.05% of 1,000,000

        ProposalStatus? status = await ExecuteAsync(proposalId);

        status.ShouldBe(ProposalStatus.PartiallyCompleted);
        RiaProposalOrder last = (await OrdersAsync(proposalId)).Single(o => o.BaseAsset == "ETH");
        last.Status.ShouldBe(RiaOrderStatus.PartiallyFilled);
        last.Error.ShouldBe(PaperVenueGateway.OutOfCash);
        last.ChildOrders.Count(c => c.Status == RiaOrderStatus.Rejected).ShouldBe(1); // no retries
        (await CashAsync(proposalId)).ShouldBeInRange(0m, 1m);
    }

    [Fact]
    public async Task A_tight_configured_tolerance_turns_a_small_shortfall_into_a_partial_fill()
    {
        int proposalId = await ApprovedAsync();
        _fixture.Timings = new ExecutionTimings
        {
            ChildOrderTimeout = TimeSpan.Zero,
            StatusPollInterval = TimeSpan.Zero,
            RetryDelay = TimeSpan.Zero,
            SpreadSlicesOverTwapWindow = false,
            ValuationStartDelay = TimeSpan.Zero,
            PausePollInterval = TimeSpan.Zero,
            CashShortfallTolerance = 0.000001m, // 1 USD on this account; DustUsd (1) is the floor
        };
        _fixture.Market = Market(50_000m * 0.9995m, 2_500m, 150m);

        (await ExecuteAsync(proposalId)).ShouldBe(ProposalStatus.PartiallyCompleted);
        (await OrdersAsync(proposalId)).Single(o => o.BaseAsset == "ETH").Status.ShouldBe(RiaOrderStatus.PartiallyFilled);
    }

    [Fact]
    public async Task A_buy_that_cannot_be_funded_at_all_still_fails_after_one_attempt()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced(), cashAsset: "USDT");
        int proposalId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            ProposalGenerationResult generated = await _fixture.ProposalService(db).GenerateAsync(accountId, ProposalKind.Rebalance, 1, default);
            generated.Success.ShouldBeTrue(generated.Error);
            proposalId = generated.ProposalId!.Value;
            _fixture.Approve(proposalId);
            (await db.PaperHoldings.SingleAsync(h => h.AccountId == accountId && h.Symbol == "USDT")).Quantity = 0m; // the cash is gone before the fills
            await db.SaveChangesAsync();
        }

        ProposalStatus? status = await ExecuteAsync(proposalId);

        status.ShouldBe(ProposalStatus.Failed);
        List<RiaProposalOrder> buys = (await OrdersAsync(proposalId)).Where(o => o.Side == RiaOrderSide.Buy).ToList();
        buys.ShouldNotBeEmpty();
        buys.ShouldAllBe(o => o.Status == RiaOrderStatus.Failed && o.FilledQuantity == 0m && o.Error == PaperVenueGateway.OutOfCash);
        buys.ShouldAllBe(o => o.ChildOrders.Count == 1);
    }

    [Fact]
    public async Task A_sell_without_the_asset_still_takes_the_old_failure_path_with_its_retries()
    {
        int proposalId = await ApprovedAsync();
        await using (RiaDbContext db = _fixture.NewDb())
        {
            int accountId = (await db.Proposals.SingleAsync(p => p.Id == proposalId)).AccountId;
            (await db.PaperHoldings.SingleAsync(h => h.AccountId == accountId && h.Symbol == "BTC")).Quantity = 0m;
            await db.SaveChangesAsync();
        }

        await ExecuteAsync(proposalId);

        RiaProposalOrder sell = (await OrdersAsync(proposalId)).Single(o => o.Side == RiaOrderSide.Sell);
        sell.Status.ShouldBe(RiaOrderStatus.Failed);
        sell.ChildOrders.Count.ShouldBe(3); // MaxConsecutiveFailures
        sell.ChildOrders.ShouldAllBe(c => c.Status == RiaOrderStatus.Rejected && c.Error != null && c.Error.StartsWith("Insufficient paper BTC"));
    }
}
