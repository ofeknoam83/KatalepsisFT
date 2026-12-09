// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tax;
using KatalepsisFT.Orbit.Tests.Engine.MarketData;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

/// <summary>
/// SQLite cannot add up decimal columns on the server (TaxService.GetAsync does, which Postgres handles), so this context
/// stores decimals as double. The values used in the tests are exact in double, so nothing is rounded.
/// </summary>
internal class SqliteDecimalContext(DbContextOptions<RiaDbContext> options) : RiaDbContext(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);
        configurationBuilder.Properties<decimal>().HaveConversion<double>();
        configurationBuilder.Properties<decimal?>().HaveConversion<double>();
    }
}

internal sealed class TaxDb : IDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection = new("DataSource=:memory:");

    public TaxDb()
    {
        _connection.Open();
        Db = NewContext();
        Db.Database.EnsureCreated();
    }

    public Microsoft.Data.Sqlite.SqliteConnection Connection => _connection;

    public RiaDbContext Db { get; }

    public RiaDbContext NewContext() => new SqliteDecimalContext(new DbContextOptionsBuilder<RiaDbContext>().UseSqlite(_connection).Options);

    public void Dispose()
    {
        Db.Dispose();
        _connection.Dispose();
    }
}

public class TaxServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly TaxDb _t = new();
    private readonly RiaAccount _account;
    private readonly RiaProposal _proposal;

    public TaxServiceTests()
    {
        _account = Seed.Account(_t.Db, Seed.Firm(_t.Db));
        _proposal = Seed.Proposal(_t.Db, _account, Seed.Model(_t.Db, "tax-m").Id, makerUserId: 1);
    }

    public void Dispose() => _t.Dispose();

    private TaxService Service() => new(_t.NewContext(), new FixedTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero)));

    /// <summary>A filled order of the proposal, with one fill.</summary>
    private int Fill(RiaOrderSide side, string asset, decimal quantity, decimal price, DateTime? at = null, InstrumentType instrument = InstrumentType.Spot, RiaProposal? proposal = null)
    {
        var order = new RiaOrder
        {
            ProposalOrder = new RiaProposalOrder
            {
                ProposalId = (proposal ?? _proposal).Id,
                Instrument = instrument,
                Symbol = asset + "/USDC",
                BaseAsset = asset,
                QuoteAsset = "USDC",
                Side = side,
                Quantity = quantity,
                ReferencePrice = price,
                NotionalUsd = quantity * price,
            },
            ClientOrderId = Guid.NewGuid().ToString("N"),
            Quantity = quantity,
            Status = RiaOrderStatus.Filled,
            FilledQuantity = quantity,
            AveragePrice = price,
            PlacedAt = at ?? Now,
        };
        order.Fills.Add(new RiaFill { Quantity = quantity, Price = price, TradeTime = at ?? Now });
        _t.Db.Orders.Add(order);
        _t.Db.SaveChanges();
        return order.Fills.Single().Id;
    }

    private void Prices(RiaAccount account, DateTime asOf, params (string Asset, decimal Price)[] prices) =>
        SeedExtras.Snapshot(
            _t.Db,
            account,
            asOf,
            1m,
            prices.Select(p => new HoldingLine { Asset = p.Asset, Instrument = "Spot", Symbol = p.Asset, PriceUsd = p.Price, Quantity = 1m }).ToArray()
        );

    [Fact]
    public async Task A_buy_fill_becomes_a_lot_and_a_sell_fill_becomes_realised_gains()
    {
        int buy = Fill(RiaOrderSide.Buy, "BTC", 2m, 40_000m, Now.AddDays(-30));
        int sell = Fill(RiaOrderSide.Sell, "BTC", 0.5m, 45_000m);

        int taken = await Service().SyncFillsAsync(_account.Id, default);

        taken.ShouldBe(2);
        await using RiaDbContext db = _t.NewContext();
        RiaTaxLot lot = await db.TaxLots.SingleAsync();
        lot.Asset.ShouldBe("BTC");
        lot.Quantity.ShouldBe(2m);
        lot.RemainingQuantity.ShouldBe(1.5m);
        lot.CostPerUnitUsd.ShouldBe(40_000m);
        lot.FillId.ShouldBe(buy);
        lot.AcquiredAt.ShouldBe(Now.AddDays(-30));
        RiaRealisedGain gain = await db.RealisedGains.SingleAsync();
        gain.LotId.ShouldBe(lot.Id);
        gain.FillId.ShouldBe(sell);
        gain.ProposalId.ShouldBe(_proposal.Id);
        gain.GainUsd.ShouldBe(2_500m);
        gain.LongTerm.ShouldBeFalse();
        (await db.TaxProfiles.SingleAsync()).LastFillId.ShouldBe(sell);
    }

    [Fact]
    public async Task Syncing_again_takes_nothing_in_and_changes_nothing()
    {
        Fill(RiaOrderSide.Buy, "BTC", 1m, 40_000m, Now.AddDays(-5));
        Fill(RiaOrderSide.Sell, "BTC", 0.25m, 41_000m);
        await Service().SyncFillsAsync(_account.Id, default);

        (await Service().SyncFillsAsync(_account.Id, default)).ShouldBe(0);

        await using RiaDbContext db = _t.NewContext();
        (await db.TaxLots.CountAsync()).ShouldBe(1);
        (await db.RealisedGains.CountAsync()).ShouldBe(1);
        (await db.TaxLots.SingleAsync()).RemainingQuantity.ShouldBe(0.75m);
    }

    [Fact]
    public async Task Fills_at_or_below_the_last_synced_id_are_ignored_and_later_ones_are_taken()
    {
        int first = Fill(RiaOrderSide.Buy, "BTC", 1m, 40_000m, Now.AddDays(-5));
        int second = Fill(RiaOrderSide.Buy, "ETH", 10m, 2_000m, Now.AddDays(-4));
        _t.Db.TaxProfiles.Add(new RiaTaxProfile { AccountId = _account.Id, LastFillId = first });
        _t.Db.SaveChanges();

        (await Service().SyncFillsAsync(_account.Id, default)).ShouldBe(1);

        await using RiaDbContext db = _t.NewContext();
        (await db.TaxLots.SingleAsync()).Asset.ShouldBe("ETH");
        (await db.TaxProfiles.SingleAsync()).LastFillId.ShouldBe(second);

        int third = Fill(RiaOrderSide.Buy, "SOL", 5m, 100m);
        (await Service().SyncFillsAsync(_account.Id, default)).ShouldBe(1);
        (await _t.NewContext().TaxProfiles.SingleAsync()).LastFillId.ShouldBe(third);
    }

    [Theory]
    [InlineData(InstrumentType.Perp)]
    [InlineData(InstrumentType.Option)]
    public async Task Perp_and_option_fills_are_not_kept_in_lots(InstrumentType instrument)
    {
        Fill(RiaOrderSide.Buy, "BTC", 1m, 40_000m, instrument: instrument);
        Fill(RiaOrderSide.Sell, "BTC", 1m, 41_000m, instrument: instrument);

        (await Service().SyncFillsAsync(_account.Id, default)).ShouldBe(0);

        await using RiaDbContext db = _t.NewContext();
        (await db.TaxLots.CountAsync()).ShouldBe(0);
        (await db.RealisedGains.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Another_accounts_fills_are_not_taken()
    {
        RiaAccount other = Seed.Account(_t.Db, Seed.Firm(_t.Db));
        RiaProposal theirs = Seed.Proposal(_t.Db, other, _proposal.ModelVersionId, makerUserId: 1);
        Fill(RiaOrderSide.Buy, "BTC", 1m, 40_000m, proposal: theirs);

        (await Service().SyncFillsAsync(_account.Id, default)).ShouldBe(0);
        (await Service().SyncFillsAsync(other.Id, default)).ShouldBe(1);

        (await _t.NewContext().TaxLots.SingleAsync()).AccountId.ShouldBe(other.Id);
    }

    [Fact]
    public async Task A_buy_and_a_sell_of_the_same_asset_in_one_run_close_the_new_lot()
    {
        // The harvest's shape: sell the old lot and buy back, all in one proposal; here the sell comes after a buy in the same run.
        Fill(RiaOrderSide.Buy, "ETH", 10m, 2_000m, Now.AddDays(-2));
        Fill(RiaOrderSide.Sell, "ETH", 4m, 1_500m, Now.AddDays(-1));
        Fill(RiaOrderSide.Buy, "ETH", 3.9m, 1_500m, Now);

        (await Service().SyncFillsAsync(_account.Id, default)).ShouldBe(3);

        await using RiaDbContext db = _t.NewContext();
        List<RiaTaxLot> lots = await db.TaxLots.OrderBy(l => l.Id).ToListAsync();
        lots.Select(l => (l.CostPerUnitUsd, l.RemainingQuantity)).ShouldBe([(2_000m, 6m), (1_500m, 3.9m)]);
        RiaRealisedGain loss = await db.RealisedGains.SingleAsync();
        loss.GainUsd.ShouldBe(-2_000m);
        loss.LotId.ShouldBe(lots[0].Id);
    }

    [Fact]
    public async Task A_sell_with_no_lot_is_booked_at_zero_gain()
    {
        Fill(RiaOrderSide.Sell, "BTC", 0.1m, 50_000m);

        await Service().SyncFillsAsync(_account.Id, default);

        RiaRealisedGain gain = await _t.NewContext().RealisedGains.SingleAsync();
        gain.LotId.ShouldBeNull();
        gain.GainUsd.ShouldBe(0m);
        gain.ProceedsUsd.ShouldBe(5_000m);
    }

    [Fact]
    public async Task Get_returns_null_for_an_unknown_account()
    {
        (await Service().GetAsync(9999, default)).ShouldBeNull();
    }

    [Fact]
    public async Task Get_values_lots_at_the_latest_snapshot_sums_by_asset_and_splits_this_years_realised_gains()
    {
        Fill(RiaOrderSide.Buy, "BTC", 1m, 60_000m, Now.AddDays(-100));
        Fill(RiaOrderSide.Buy, "BTC", 1m, 50_000m, Now.AddDays(-40));
        Fill(RiaOrderSide.Buy, "ETH", 10m, 2_000m, Now.AddDays(-20));
        Fill(RiaOrderSide.Buy, "SOL", 100m, 100m, Now.AddDays(-500));
        Fill(RiaOrderSide.Sell, "SOL", 10m, 160m, Now.AddDays(-3)); // +600, long term
        Fill(RiaOrderSide.Sell, "ETH", 1m, 1_000m, Now.AddDays(-2)); // -1000, short term
        await Service().SyncFillsAsync(_account.Id, default);
        Prices(_account, Now.AddDays(-2), ("BTC", 1m)); // an older snapshot, must not be used
        Prices(_account, Now.AddHours(-1), ("BTC", 55_000m), ("ETH", 1_800m), ("SOL", 150m));
        Prices(_account, Now.AddDays(-9), ("BTC", 2m));

        TaxDto tax = (await Service().GetAsync(_account.Id, default))!;

        tax.Taxable.ShouldBeTrue();
        tax.NotTaxableReason.ShouldBeNull();
        tax.PricesAsOf.ShouldBe(Now.AddHours(-1));
        tax.Lots.Count.ShouldBe(4);
        tax.Lots.Select(l => l.GainUsd).ShouldBe(tax.Lots.Select(l => l.GainUsd).OrderBy(g => g));
        TaxAssetDto btc = tax.Assets.Single(a => a.Asset == "BTC");
        (btc.Lots, btc.Quantity, btc.CostUsd, btc.ValueUsd, btc.UnrealisedGainUsd).ShouldBe((2, 2m, 110_000m, 110_000m, 0m));
        TaxAssetDto eth = tax.Assets.Single(a => a.Asset == "ETH");
        (eth.Quantity, eth.CostUsd, eth.ValueUsd, eth.UnrealisedGainUsd).ShouldBe((9m, 18_000m, 16_200m, -1_800m));
        TaxAssetDto sol = tax.Assets.Single(a => a.Asset == "SOL");
        sol.UnrealisedGainUsd.ShouldBe(90m * 50m);
        tax.CostUsd.ShouldBe(110_000m + 18_000m + 9_000m);
        tax.UnrealisedGainUsd.ShouldBe(5_000m + 4_500m); // the 50k BTC lot and SOL
        tax.UnrealisedLossUsd.ShouldBe(5_000m + 1_800m); // the 60k BTC lot and ETH
        tax.RealisedThisYear.Year.ShouldBe(2026);
        tax.RealisedThisYear.LongTermUsd.ShouldBe(600m);
        tax.RealisedThisYear.ShortTermUsd.ShouldBe(-1_000m);
        tax.RealisedThisYear.TotalUsd.ShouldBe(-400m);
        tax.Realised.Count.ShouldBe(2);
        tax.Realised[0].Asset.ShouldBe("ETH"); // newest first
    }

    [Fact]
    public async Task Get_counts_only_losses_beyond_the_threshold_as_harvestable_and_prices_the_saving()
    {
        Fill(RiaOrderSide.Buy, "ETH", 10m, 2_000m, Now.AddDays(-20)); // -2000 at 1800: harvestable, short term
        Fill(RiaOrderSide.Buy, "SOL", 10m, 100m, Now.AddDays(-20)); // -100 at 90: below the 500 threshold
        Fill(RiaOrderSide.Buy, "ADA", 1_000m, 2m, Now.AddDays(-400)); // -1000 at 1.5... long term
        await Service().SyncFillsAsync(_account.Id, default);
        Prices(_account, Now, ("ETH", 1_800m), ("SOL", 90m), ("ADA", 1.5m));

        TaxDto tax = (await Service().GetAsync(_account.Id, default))!;

        tax.Lots.Where(l => l.Harvestable).Select(l => l.Asset).OrderBy(a => a).ShouldBe(["ADA", "ETH"]);
        tax.HarvestableLossUsd.ShouldBe(2_000m + 500m);
        tax.EstimatedTaxSavingUsd.ShouldBe(2_000m * 0.37m + 500m * 0.20m);
        tax.UnrealisedLossUsd.ShouldBe(2_000m + 100m + 500m);
    }

    [Fact]
    public async Task Get_reports_a_lot_without_a_price_as_a_total_loss_that_is_not_harvestable()
    {
        Fill(RiaOrderSide.Buy, "XYZ", 100m, 100m, Now.AddDays(-20));
        await Service().SyncFillsAsync(_account.Id, default);

        TaxDto tax = (await Service().GetAsync(_account.Id, default))!;

        tax.PricesAsOf.ShouldBeNull();
        tax.Lots.ShouldHaveSingleItem().Harvestable.ShouldBeFalse();
        tax.HarvestableLossUsd.ShouldBe(0m);
    }

    [Fact]
    public async Task An_ira_is_not_taxable_and_has_nothing_harvestable_even_with_losses()
    {
        _account.AccountType = RiaAccountType.Ira;
        _t.Db.SaveChanges();
        Fill(RiaOrderSide.Buy, "ETH", 10m, 2_000m, Now.AddDays(-20));
        await Service().SyncFillsAsync(_account.Id, default);
        Prices(_account, Now, ("ETH", 1_000m));

        TaxDto tax = (await Service().GetAsync(_account.Id, default))!;

        tax.Taxable.ShouldBeFalse();
        tax.NotTaxableReason.ShouldNotBeNullOrWhiteSpace();
        tax.Lots.ShouldHaveSingleItem().Harvestable.ShouldBeFalse();
        tax.HarvestableLossUsd.ShouldBe(0m);
        tax.EstimatedTaxSavingUsd.ShouldBe(0m);
        tax.UnrealisedLossUsd.ShouldBe(10_000m);
        TaxService.IsTaxable(_account).ShouldBeFalse();
    }

    [Fact]
    public async Task Last_years_realised_gains_are_listed_but_not_in_this_years_totals()
    {
        Fill(RiaOrderSide.Sell, "BTC", 1m, 50_000m, new DateTime(2025, 12, 31, 23, 0, 0, DateTimeKind.Utc));
        Fill(RiaOrderSide.Sell, "ETH", 1m, 2_000m, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await Service().SyncFillsAsync(_account.Id, default);
        _t.Db.RealisedGains.ToList().ForEach(g => g.GainUsd = g.Asset == "BTC" ? 10m : 5m);
        _t.Db.SaveChanges();

        TaxDto tax = (await Service().GetAsync(_account.Id, default))!;

        tax.Realised.Count.ShouldBe(2);
        tax.RealisedThisYear.TotalUsd.ShouldBe(5m);
    }

    [Fact]
    public async Task Summary_lists_accounts_with_lots_by_harvestable_loss_and_can_be_limited_to_a_firm()
    {
        RiaAccount other = Seed.Account(_t.Db, Seed.Firm(_t.Db));
        RiaProposal theirs = Seed.Proposal(_t.Db, other, _proposal.ModelVersionId, makerUserId: 1);
        RiaAccount empty = Seed.Account(_t.Db, Seed.Firm(_t.Db));
        Fill(RiaOrderSide.Buy, "ETH", 10m, 2_000m, Now.AddDays(-20));
        Fill(RiaOrderSide.Buy, "ETH", 10m, 3_000m, Now.AddDays(-20), proposal: theirs);
        await Service().SyncFillsAsync(_account.Id, default);
        await Service().SyncFillsAsync(other.Id, default);
        Prices(_account, Now, ("ETH", 1_500m));
        Prices(other, Now, ("ETH", 1_500m));

        TaxSummaryDto all = await Service().SummaryAsync(null, default);
        TaxSummaryDto one = await Service().SummaryAsync(_account.FirmId, default);

        all.Accounts.Select(a => a.AccountId).ShouldBe([other.Id, _account.Id]);
        all.AccountsWithLosses.ShouldBe(2);
        all.HarvestableLossUsd.ShouldBe(15_000m + 5_000m);
        all.Accounts.ShouldNotContain(a => a.AccountId == empty.Id);
        one.Accounts.ShouldHaveSingleItem().AccountId.ShouldBe(_account.Id);
        one.EstimatedTaxSavingUsd.ShouldBe(5_000m * 0.37m);
    }

    [Theory]
    [InlineData(-0.01, 0.2, 500, "rate")]
    [InlineData(0.71, 0.2, 500, "rate")]
    [InlineData(0.37, -0.1, 500, "rate")]
    [InlineData(0.37, 0.71, 500, "rate")]
    [InlineData(0.37, 0.2, -1, "loss")]
    [InlineData(0.37, 0.2, 10_000_001, "loss")]
    public async Task Settings_outside_the_allowed_ranges_are_refused_and_nothing_is_stored(double shortRate, double longRate, double threshold, string about)
    {
        string? error = await Service().SaveSettingsAsync(_account.Id, new TaxSettingsInput((decimal)shortRate, (decimal)longRate, (decimal)threshold), 5, default);

        error.ShouldNotBeNull().ShouldContain(about, Case.Insensitive);
        (await _t.NewContext().TaxProfiles.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Settings_at_the_limits_are_accepted_stored_audited_and_read_back()
    {
        (await Service().SaveSettingsAsync(_account.Id, new TaxSettingsInput(0.7m, 0m, 0m), 5, default)).ShouldBeNull();
        (await Service().SaveSettingsAsync(_account.Id, new TaxSettingsInput(0.30m, 0.15m, 10_000_000m), 5, default)).ShouldBeNull();

        await using RiaDbContext db = _t.NewContext();
        RiaTaxProfile profile = await db.TaxProfiles.SingleAsync();
        (profile.ShortTermRate, profile.LongTermRate, profile.HarvestThresholdUsd).ShouldBe((0.30m, 0.15m, 10_000_000m));
        (await db.AuditEvents.CountAsync(e => e.Type == "TaxSettingsChanged" && e.SubjectId == _account.Id)).ShouldBe(2);
        TaxDto tax = (await Service().GetAsync(_account.Id, default))!;
        tax.Settings.ShortTermRate.ShouldBe(0.30m);
        tax.Settings.LotMethod.ShouldBe("Highest cost first");
    }

    [Fact]
    public async Task Settings_for_an_unknown_account_are_refused()
    {
        (await Service().SaveSettingsAsync(9999, new TaxSettingsInput(0.3m, 0.2m, 100m), 5, default)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Saving_settings_keeps_the_sync_position()
    {
        int fill = Fill(RiaOrderSide.Buy, "BTC", 1m, 40_000m);
        await Service().SyncFillsAsync(_account.Id, default);

        await Service().SaveSettingsAsync(_account.Id, new TaxSettingsInput(0.3m, 0.2m, 100m), 5, default);

        (await _t.NewContext().TaxProfiles.SingleAsync()).LastFillId.ShouldBe(fill);
        (await Service().SyncFillsAsync(_account.Id, default)).ShouldBe(0);
    }

    [Theory]
    [InlineData(1)] // after nothing is saved
    [InlineData(2)] // after the first lot was saved
    [InlineData(3)] // at the last save, which holds the gains and the profile
    public async Task A_run_that_fails_part_way_stores_nothing_and_a_later_run_books_every_fill_once(int failOnSave)
    {
        Fill(RiaOrderSide.Buy, "BTC", 1m, 40_000m, Now.AddDays(-5));
        Fill(RiaOrderSide.Buy, "ETH", 5m, 2_000m, Now.AddDays(-4));
        Fill(RiaOrderSide.Sell, "BTC", 0.5m, 45_000m);
        var failing = new ThrowingDecimalContext(new DbContextOptionsBuilder<RiaDbContext>().UseSqlite(_t.Connection).Options)
        {
            Failure = (call, _) => call == failOnSave ? new InvalidOperationException("boom") : null,
        };

        await Should.ThrowAsync<InvalidOperationException>(() => new TaxService(failing, new FixedTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero))).SyncFillsAsync(_account.Id, default));

        await using (RiaDbContext db = _t.NewContext())
        {
            (await db.TaxLots.CountAsync()).ShouldBe(0);
            (await db.RealisedGains.CountAsync()).ShouldBe(0);
            (await db.TaxProfiles.CountAsync()).ShouldBe(0);
        }

        (await Service().SyncFillsAsync(_account.Id, default)).ShouldBe(3);
        (await Service().SyncFillsAsync(_account.Id, default)).ShouldBe(0);
        await using (RiaDbContext db = _t.NewContext())
        {
            (await db.TaxLots.OrderBy(l => l.Id).Select(l => new { l.Asset, l.RemainingQuantity }).ToListAsync()).Select(l => (l.Asset, l.RemainingQuantity)).ShouldBe([("BTC", 0.5m), ("ETH", 5m)]);
            (await db.RealisedGains.CountAsync()).ShouldBe(1);
            (await db.RealisedGains.SingleAsync()).GainUsd.ShouldBe(2_500m);
        }
    }
}
