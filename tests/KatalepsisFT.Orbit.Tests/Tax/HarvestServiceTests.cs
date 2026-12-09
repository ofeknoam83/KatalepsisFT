// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tax;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Tests.Execution;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

public class HarvestServiceTests : IDisposable
{
    private readonly ExecutionFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    /// <summary>1 BTC (market 50,000) and 10 ETH (market 2,500) plus cash, on a 50/30/20 model.</summary>
    private int SeedAccount(RiaAccountRestrictions? restrictions = null, decimal maxOrderUsd = 0m, bool subscribe = true, RiaAccountType type = RiaAccountType.Individual, Dictionary<string, decimal>? spot = null)
    {
        int id = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            restrictions: restrictions,
            maxOrderUsd: maxOrderUsd,
            subscribe: subscribe,
            spot: spot ?? new Dictionary<string, decimal> { ["BTC"] = 1m, ["ETH"] = 10m, ["USDT"] = 25_000m }
        );
        if (type != RiaAccountType.Individual)
        {
            using RiaDbContext db = _fixture.NewDb();
            db.Accounts.Single(a => a.Id == id).AccountType = type;
            db.SaveChanges();
        }

        return id;
    }

    private void Lot(int accountId, string asset, decimal quantity, decimal cost, int daysAgo = 30)
    {
        using RiaDbContext db = _fixture.NewDb();
        db.TaxLots.Add(
            new RiaTaxLot
            {
                AccountId = accountId,
                Asset = asset,
                AcquiredAt = DateTime.UtcNow.AddDays(-daysAgo),
                Quantity = quantity,
                RemainingQuantity = quantity,
                CostPerUnitUsd = cost,
            }
        );
        db.SaveChanges();
    }

    private async Task<ProposalGenerationResult> GenerateAsync(int accountId, params string[] only)
    {
        await using RiaDbContext db = _fixture.NewDb();
        return await Harvest(db).GenerateAsync(accountId, only, 7, default);
    }

    private HarvestService Harvest(RiaDbContext db) =>
        new(
            db,
            new AccountData(db),
            _fixture.Evaluator(db, null),
            new TaxService(db, TimeProvider.System),
            Options.Create(_fixture.Options),
            TimeProvider.System,
            NullLogger<HarvestService>.Instance
        );

    private async Task<(RiaProposal Proposal, List<RiaProposalOrder> Orders)> LoadAsync(int proposalId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        RiaProposal proposal = await db.Proposals.AsNoTracking().SingleAsync(p => p.Id == proposalId);
        return (proposal, await db.ProposalOrders.AsNoTracking().Where(o => o.ProposalId == proposalId).OrderBy(o => o.Sequence).ToListAsync());
    }

    [Fact]
    public async Task An_ira_is_refused_whatever_its_losses()
    {
        int id = SeedAccount(type: RiaAccountType.Ira);
        Lot(id, "BTC", 1m, 70_000m);

        ProposalGenerationResult result = await GenerateAsync(id);

        result.Success.ShouldBeFalse();
        result.ProposalId.ShouldBeNull();
        result.Error.ShouldBe(TaxService.NotTaxableReason(new RiaAccount { AccountType = RiaAccountType.Ira }));
        await using RiaDbContext db = _fixture.NewDb();
        (await db.Proposals.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task An_account_with_an_open_proposal_is_refused_and_a_finished_one_does_not_block()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 1m, 70_000m);
        int versionId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            versionId = (await db.Subscriptions.SingleAsync(s => s.AccountId == id)).ModelVersionId;
            db.Proposals.Add(new RiaProposal { AccountId = id, ModelVersionId = versionId, Status = ProposalStatus.Completed, CreatedAt = DateTime.UtcNow });
            db.Proposals.Add(new RiaProposal { AccountId = id, ModelVersionId = versionId, Status = ProposalStatus.PendingApproval, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        ProposalGenerationResult refused = await GenerateAsync(id);

        refused.Success.ShouldBeFalse();
        refused.Error.ShouldNotBeNull().ShouldContain("still open");

        await using (RiaDbContext db = _fixture.NewDb())
        {
            RiaProposal open = await db.Proposals.SingleAsync(p => p.Status == ProposalStatus.PendingApproval);
            open.Status = ProposalStatus.Cancelled;
            await db.SaveChangesAsync();
        }

        (await GenerateAsync(id)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task An_account_without_a_loss_beyond_the_threshold_gets_no_proposal()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 1m, 50_400m); // 400 under water: below the 500 default
        Lot(id, "ETH", 10m, 2_000m); // in profit

        ProposalGenerationResult result = await GenerateAsync(id);

        result.Success.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("nothing to harvest");
        await using RiaDbContext db = _fixture.NewDb();
        (await db.Proposals.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task An_account_with_no_lots_or_no_model_gets_no_proposal()
    {
        int none = SeedAccount();
        int unsubscribed = SeedAccount(subscribe: false);
        Lot(unsubscribed, "BTC", 1m, 70_000m);

        (await GenerateAsync(none)).Success.ShouldBeFalse();
        (await GenerateAsync(unsubscribed)).Error.ShouldNotBeNull().ShouldContain("model");
        (await GenerateAsync(9999)).Error.ShouldNotBeNull().ShouldContain("not found");
    }

    [Fact]
    public async Task A_threshold_set_by_the_adviser_decides_what_counts()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 1m, 50_400m);
        await using (RiaDbContext db = _fixture.NewDb())
        {
            db.TaxProfiles.Add(new RiaTaxProfile { AccountId = id, HarvestThresholdUsd = 100m });
            await db.SaveChangesAsync();
        }

        (await GenerateAsync(id)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task Loss_lots_make_a_pending_proposal_with_one_sell_per_asset_and_a_slightly_smaller_buy_back_after_it()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 0.5m, 70_000m); // -10,000
        Lot(id, "BTC", 0.5m, 55_000m); // -2,500
        Lot(id, "ETH", 10m, 2_000m); // +5,000: not sold
        Lot(id, "BTC", 0.2m, 50_100m); // -20: below the threshold, and held beyond what the others use

        ProposalGenerationResult result = await GenerateAsync(id);

        result.Success.ShouldBeTrue(result.Error);
        (RiaProposal proposal, List<RiaProposalOrder> orders) = await LoadAsync(result.ProposalId!.Value);
        proposal.Kind.ShouldBe(ProposalKind.TaxLossHarvest);
        proposal.Status.ShouldBe(ProposalStatus.PendingApproval);
        proposal.RequiredApprovals.ShouldBe(1);
        proposal.CreatedByUserId.ShouldBe(7);
        orders.Select(o => (o.Side, o.BaseAsset)).ShouldBe([(RiaOrderSide.Sell, "BTC"), (RiaOrderSide.Buy, "BTC")]);
        orders.Select(o => o.Sequence).ShouldBe([1, 2]);
        orders[0].Quantity.ShouldBe(1m);
        orders[1].Quantity.ShouldBe(1m * (1m - HarvestService.BuyBackHaircut));
        orders.ShouldAllBe(o => o.Instrument == InstrumentType.Spot && o.ReferencePrice == 50_000m && o.QuoteAsset == "USDT");
        HarvestPlan plan = RiaJson.Deserialize<ProposalTargets>(proposal.TargetsJson).Harvest.ShouldNotBeNull();
        plan.Lots.Count.ShouldBe(2);
        plan.Lots.Select(l => l.Quantity).ShouldBe([0.5m, 0.5m]);
        plan.ExpectedLossUsd.ShouldBe(12_500m);
        plan.EstimatedTaxSavingUsd.ShouldBe(12_500m * 0.37m);
        plan.NotBoughtBack.ShouldBeEmpty();
        List<PreTradeCheckResult> checks = RiaJson.Deserialize<List<PreTradeCheckResult>>(proposal.ChecksJson);
        checks.ShouldNotContain(c => c.Code == CheckCodes.PostTradeBand);
        checks.ShouldContain(c => c.Code == "TAX_LOTS" && c.Passed);
    }

    [Fact]
    public async Task Only_the_losing_assets_are_sold_one_sell_each_and_buy_backs_follow_all_the_sells()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 1m, 60_000m); // -10,000
        Lot(id, "ETH", 10m, 3_000m); // -5,000

        ProposalGenerationResult result = await GenerateAsync(id);

        (_, List<RiaProposalOrder> orders) = await LoadAsync(result.ProposalId!.Value);
        orders.Select(o => (o.Side, o.BaseAsset)).ShouldBe([(RiaOrderSide.Sell, "BTC"), (RiaOrderSide.Sell, "ETH"), (RiaOrderSide.Buy, "BTC"), (RiaOrderSide.Buy, "ETH")]);
    }

    [Fact]
    public async Task The_assets_to_harvest_can_be_limited()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 1m, 60_000m);
        Lot(id, "ETH", 10m, 3_000m);

        ProposalGenerationResult result = await GenerateAsync(id, "eth");

        (_, List<RiaProposalOrder> orders) = await LoadAsync(result.ProposalId!.Value);
        orders.Select(o => o.BaseAsset).Distinct().ShouldBe(["ETH"]);
    }

    [Fact]
    public async Task An_excluded_asset_is_sold_for_its_loss_but_not_bought_back()
    {
        int id = SeedAccount(new RiaAccountRestrictions { ExcludedAssets = ["BTC"] });
        Lot(id, "BTC", 1m, 60_000m);
        Lot(id, "ETH", 10m, 3_000m);

        ProposalGenerationResult result = await GenerateAsync(id);

        result.Success.ShouldBeTrue(result.Error);
        (RiaProposal proposal, List<RiaProposalOrder> orders) = await LoadAsync(result.ProposalId!.Value);
        orders.Select(o => (o.Side, o.BaseAsset)).ShouldBe([(RiaOrderSide.Sell, "BTC"), (RiaOrderSide.Sell, "ETH"), (RiaOrderSide.Buy, "ETH")]);
        RiaJson.Deserialize<ProposalTargets>(proposal.TargetsJson).Harvest!.NotBoughtBack.ShouldBe(["BTC"]);
    }

    [Fact]
    public async Task The_quantity_sold_is_capped_by_the_accounts_max_order_size_highest_cost_lots_first()
    {
        int id = SeedAccount(maxOrderUsd: 20_000m);
        Lot(id, "BTC", 0.5m, 70_000m);
        Lot(id, "BTC", 0.5m, 55_000m);

        ProposalGenerationResult result = await GenerateAsync(id);

        result.Success.ShouldBeTrue(result.Error);
        (RiaProposal proposal, List<RiaProposalOrder> orders) = await LoadAsync(result.ProposalId!.Value);
        orders[0].Quantity.ShouldBe(0.4m); // 20,000 / 50,000
        orders.ShouldAllBe(o => o.NotionalUsd <= 20_000m);
        HarvestLotPlan only = RiaJson.Deserialize<ProposalTargets>(proposal.TargetsJson).Harvest!.Lots.ShouldHaveSingleItem();
        only.CostPerUnitUsd.ShouldBe(70_000m);
        only.Quantity.ShouldBe(0.4m);
        only.LossUsd.ShouldBe(8_000m);
    }

    [Fact]
    public async Task The_sale_never_exceeds_what_the_account_holds()
    {
        int id = SeedAccount(); // holds 1 BTC
        Lot(id, "BTC", 3m, 60_000m); // lots say more than is held

        ProposalGenerationResult result = await GenerateAsync(id);

        (_, List<RiaProposalOrder> orders) = await LoadAsync(result.ProposalId!.Value);
        orders[0].Quantity.ShouldBe(1m);
    }

    [Fact]
    public async Task A_halted_account_gets_no_proposal()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 1m, 60_000m);
        await using (RiaDbContext db = _fixture.NewDb())
        {
            (await db.Accounts.SingleAsync(a => a.Id == id)).IsHalted = true;
            await db.SaveChangesAsync();
        }

        ProposalGenerationResult result = await GenerateAsync(id);

        result.Success.ShouldBeFalse();
        result.ProposalId.ShouldBeNull();
    }

    [Fact]
    public async Task Run_through_the_executor_and_synced_the_loss_is_realised_and_new_lots_stand_at_the_new_price()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 0.5m, 70_000m);
        Lot(id, "BTC", 0.5m, 55_000m);
        ProposalGenerationResult generated = await GenerateAsync(id);
        generated.Success.ShouldBeTrue(generated.Error);
        int proposalId = generated.ProposalId!.Value;
        _fixture.Approve(proposalId);

        await using (RiaDbContext db = _fixture.NewDb())
        {
            ProposalStatus? status = await _fixture.Executor(db, _fixture.PaperFactory(db)).ExecuteAsync(proposalId, default);
            status.ShouldBe(ProposalStatus.Completed);
        }

        await using (RiaDbContext db = _fixture.NewDb())
        {
            (await new TaxService(db, TimeProvider.System).SyncFillsAsync(id, default)).ShouldBeGreaterThan(2); // each parent order is filled in slices
            (await new TaxService(db, TimeProvider.System).SyncFillsAsync(id, default)).ShouldBe(0);
        }

        await using (RiaDbContext db = _fixture.NewDb())
        {
            List<RiaRealisedGain> gains = await db.RealisedGains.Where(g => g.AccountId == id).ToListAsync();
            gains.Count.ShouldBeGreaterThanOrEqualTo(2);
            string dump = string.Join("; ", gains.Select(g => $"fill {g.FillId} lot {g.LotId} q {g.Quantity} gain {g.GainUsd} cost {g.CostUsd}"));
            gains.ShouldAllBe(g => g.ProposalId == proposalId && g.LotId != null && (g.GainUsd < 0m || g.Quantity < 0.000001m), dump); // a rounding sliver of a slice may be worth nothing
            // 12,500 at the reference price, a little more after the simulated cost on the sale
            gains.Sum(g => g.GainUsd).ShouldBeInRange(-13_000m, -12_500m);
            List<RiaTaxLot> lots = await db.TaxLots.Where(l => l.AccountId == id).OrderBy(l => l.Id).ToListAsync();
            lots.Where(l => l.FillId == null).ShouldAllBe(l => l.RemainingQuantity == 0m);
            List<RiaTaxLot> fresh = lots.Where(l => l.FillId != null).ToList();
            fresh.ShouldAllBe(l => l.Asset == "BTC" && l.CostPerUnitUsd >= 49_900m && l.CostPerUnitUsd <= 50_100m && l.RemainingQuantity == l.Quantity);
            fresh.Sum(l => l.RemainingQuantity).ShouldBe(0.997m);

            HarvestOutcomeDto outcome = (await Harvest(db).OutcomeAsync(proposalId, default)).ShouldNotBeNull();
            outcome.Realised.ShouldBeTrue();
            outcome.RealisedGainUsd.ShouldBe(gains.Sum(g => g.GainUsd));
            outcome.ShortTermUsd.ShouldBe(outcome.RealisedGainUsd);
            outcome.LongTermUsd.ShouldBe(0m);
            outcome.Plan.ExpectedLossUsd.ShouldBe(12_500m);
        }
    }

    [Fact]
    public async Task Outcome_is_not_realised_before_execution_and_null_for_a_rebalance_or_unknown_proposal()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 1m, 60_000m);
        ProposalGenerationResult generated = await GenerateAsync(id);
        await using RiaDbContext db = _fixture.NewDb();
        RiaProposal rebalance = new() { AccountId = id, ModelVersionId = (await db.Subscriptions.SingleAsync()).ModelVersionId, Kind = ProposalKind.Rebalance, Status = ProposalStatus.Cancelled, CreatedAt = DateTime.UtcNow };
        db.Proposals.Add(rebalance);
        await db.SaveChangesAsync();

        HarvestOutcomeDto before = (await Harvest(db).OutcomeAsync(generated.ProposalId!.Value, default)).ShouldNotBeNull();

        before.Realised.ShouldBeFalse();
        before.RealisedGainUsd.ShouldBe(0m);
        before.Plan.Lots.ShouldHaveSingleItem();
        (await Harvest(db).OutcomeAsync(rebalance.Id, default)).ShouldBeNull();
        (await Harvest(db).OutcomeAsync(9999, default)).ShouldBeNull();
    }

    // ------------------------------------------------------------ the threshold is judged across an asset's lots

    private static readonly Dictionary<string, decimal> BtcOnly = new() { ["BTC"] = 1.005m, ["USDT"] = 25_000m };

    private async Task<HarvestPlan> PlanAsync(ProposalGenerationResult result) =>
        RiaJson.Deserialize<ProposalTargets>((await LoadAsync(result.ProposalId!.Value)).Proposal.TargetsJson).Harvest.ShouldNotBeNull();

    [Fact]
    public async Task A_small_loss_lot_is_sold_along_with_the_big_one_of_the_same_asset()
    {
        int id = SeedAccount(spot: BtcOnly);
        Lot(id, "BTC", 0.005m, 100_000m); // -250 on its own: under the 500 threshold
        Lot(id, "BTC", 1m, 90_000m); // -40,000

        ProposalGenerationResult result = await GenerateAsync(id);

        result.Success.ShouldBeTrue(result.Error);
        HarvestPlan plan = await PlanAsync(result);
        plan.Lots.Select(l => (l.CostPerUnitUsd, l.Quantity)).ShouldBe([(100_000m, 0.005m), (90_000m, 1m)]); // highest cost first
        (await LoadAsync(result.ProposalId!.Value)).Orders[0].Quantity.ShouldBe(1.005m);
        plan.ExpectedLossUsd.ShouldBe(250m + 40_000m);
    }

    [Fact]
    public async Task Five_lots_each_under_the_threshold_are_all_sold_when_together_they_reach_it()
    {
        int id = SeedAccount(spot: BtcOnly);
        for (int i = 0; i < 5; i++)
        {
            Lot(id, "BTC", 0.01m, 90_000m); // each -400 at 50,000
        }

        ProposalGenerationResult result = await GenerateAsync(id);

        result.Success.ShouldBeTrue(result.Error);
        HarvestPlan plan = await PlanAsync(result);
        plan.Lots.Count.ShouldBe(5);
        plan.ExpectedLossUsd.ShouldBe(2_000m);
        (await LoadAsync(result.ProposalId!.Value)).Orders[0].Quantity.ShouldBe(0.05m);
    }

    [Fact]
    public async Task An_asset_whose_total_loss_is_under_the_threshold_is_not_sold_even_beside_one_that_is()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 0.01m, 90_000m); // -400
        Lot(id, "BTC", 0.01m, 89_000m); // -390: BTC's losses are 790 and count
        Lot(id, "ETH", 10m, 2_520m); // -200: ETH's are 200 and do not

        ProposalGenerationResult result = await GenerateAsync(id);

        result.Success.ShouldBeTrue(result.Error);
        (await PlanAsync(result)).Lots.Select(l => l.Asset).Distinct().ShouldBe(["BTC"]);
    }

    [Fact]
    public async Task A_lot_in_profit_of_a_harvested_asset_is_never_sold()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 0.5m, 60_000m); // -5,000
        Lot(id, "BTC", 0.4m, 40_000m); // +4,000: kept, and it does not offset the loss

        ProposalGenerationResult result = await GenerateAsync(id);

        HarvestPlan plan = await PlanAsync(result);
        plan.Lots.ShouldHaveSingleItem().CostPerUnitUsd.ShouldBe(60_000m);
        (await LoadAsync(result.ProposalId!.Value)).Orders[0].Quantity.ShouldBe(0.5m);
    }

    [Fact]
    public async Task Gains_do_not_make_up_for_a_total_loss_under_the_threshold_and_the_refusal_names_assets()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 0.01m, 90_000m); // -400
        Lot(id, "BTC", 1m, 10_000m); // a big gain

        ProposalGenerationResult result = await GenerateAsync(id);

        result.Success.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldStartWith("No asset is at a loss of 500 USD or more across its lots");
    }

    [Fact]
    public async Task The_tax_page_and_the_harvest_agree_on_what_can_be_realised()
    {
        int id = SeedAccount(spot: BtcOnly);
        Lot(id, "BTC", 0.5m, 70_000m);
        Lot(id, "BTC", 0.5m, 55_000m);
        Lot(id, "BTC", 0.005m, 100_000m);
        Lot(id, "BTC", 0.3m, 20_000m); // a gain
        ProposalGenerationResult result = await GenerateAsync(id);
        HarvestPlan plan = await PlanAsync(result);

        // the same lots and prices on a database the page can sum on
        using var page = new TaxDb();
        RiaAccount account = Seed.Account(page.Db, Seed.Firm(page.Db));
        foreach ((decimal quantity, decimal cost) in new[] { (0.5m, 70_000m), (0.5m, 55_000m), (0.005m, 100_000m), (0.3m, 20_000m) })
        {
            page.Db.TaxLots.Add(new RiaTaxLot { AccountId = account.Id, Asset = "BTC", AcquiredAt = DateTime.UtcNow.AddDays(-30), Quantity = quantity, RemainingQuantity = quantity, CostPerUnitUsd = cost });
        }

        page.Db.SaveChanges();
        SeedExtras.Snapshot(page.Db, account, DateTime.UtcNow, 1m, new HoldingLine { Asset = "BTC", Instrument = "Spot", Symbol = "BTC", PriceUsd = 50_000m, Quantity = 1m });
        TaxDto tax = (await new TaxService(page.NewContext(), TimeProvider.System).GetAsync(account.Id, default))!;

        plan.ExpectedLossUsd.ShouldBe(tax.HarvestableLossUsd);
        plan.EstimatedTaxSavingUsd.ShouldBe(tax.EstimatedTaxSavingUsd);
        plan.Lots.Count.ShouldBe(tax.Lots.Count(l => l.Harvestable));
    }

    // ------------------------------------------------------------ edges

    [Fact]
    public async Task An_account_with_no_order_cap_and_an_asset_priced_below_one_dollar_is_harvested_without_overflow()
    {
        _fixture.Market = new KatalepsisFT.Orbit.Engine.MarketSnapshot { AsOf = _fixture.Market.AsOf, Prices = new Dictionary<string, decimal>(_fixture.Market.Prices) { ["DOGE"] = 0.1m } };
        int id = SeedAccount(maxOrderUsd: 0m, spot: new Dictionary<string, decimal> { ["DOGE"] = 100_000m, ["USDT"] = 25_000m });
        Lot(id, "DOGE", 100_000m, 0.2m); // -10,000

        ProposalGenerationResult result = await GenerateAsync(id);

        result.ProposalId.ShouldNotBeNull(result.Error);
        (await LoadAsync(result.ProposalId!.Value)).Orders[0].Quantity.ShouldBe(100_000m);
    }

    [Fact]
    public async Task Null_and_blank_entries_in_the_asset_list_are_ignored_like_no_list()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 1m, 60_000m);
        Lot(id, "ETH", 10m, 3_000m);

        ProposalGenerationResult result = await GenerateAsync(id, null!, " ", "");

        result.Success.ShouldBeTrue(result.Error);
        (await LoadAsync(result.ProposalId!.Value)).Orders.Where(o => o.Side == RiaOrderSide.Sell).Select(o => o.BaseAsset).ShouldBe(["BTC", "ETH"]);
    }

    [Fact]
    public async Task A_database_conflict_while_saving_the_harvest_is_a_conflict_not_an_error()
    {
        int id = SeedAccount();
        Lot(id, "BTC", 1m, 60_000m);
        var db = new ThrowingContext(new DbContextOptionsBuilder<RiaDbContext>().UseSqlite(_fixture.Connection).Options)
        {
            Failure = (_, tracker) => tracker.Entries<RiaProposal>().Any(e => e.State == EntityState.Added) ? new DbUpdateException("duplicate") : null,
        };
        var tax = new TaxService(db, TimeProvider.System);
        var harvest = new HarvestService(db, new AccountData(db), _fixture.Evaluator(db, null), tax, Options.Create(_fixture.Options), TimeProvider.System, NullLogger<HarvestService>.Instance);
        var handler = new TaxHandlers(tax, harvest, TestUsers.Trader(3));

        IRequestEvent result = await handler.Handle(new GenerateHarvestCommand(id, null), default);

        result.ShouldBeOfType<ConflictEvent>();
        await using RiaDbContext check = _fixture.NewDb();
        (await check.Proposals.CountAsync()).ShouldBe(0);
    }
}
