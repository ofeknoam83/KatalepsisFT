// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.Tax;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

public class TaxLotLedgerTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static RiaTaxLot Lot(int id, decimal quantity, decimal cost, DateTime? acquired = null, string asset = "BTC") =>
        new()
        {
            Id = id,
            AccountId = 1,
            Asset = asset,
            AcquiredAt = acquired ?? Now.AddDays(-10),
            Quantity = quantity,
            RemainingQuantity = quantity,
            CostPerUnitUsd = cost,
        };

    private static List<RiaRealisedGain> Sell(IEnumerable<RiaTaxLot> lots, decimal quantity, decimal price) =>
        TaxLotLedger.Dispose(1, "BTC", lots, quantity, price, Now, fillId: 9, proposalId: 3);

    [Fact]
    public void Disposal_takes_the_highest_cost_lot_first_whatever_the_order_given()
    {
        RiaTaxLot cheap = Lot(1, 1m, 100m);
        RiaTaxLot dear = Lot(2, 1m, 300m);
        RiaTaxLot middle = Lot(3, 1m, 200m);

        List<RiaRealisedGain> gains = Sell([cheap, dear, middle], 1m, 250m);

        gains.ShouldHaveSingleItem().LotId.ShouldBe(2);
        gains[0].GainUsd.ShouldBe(-50m);
        dear.RemainingQuantity.ShouldBe(0m);
        cheap.RemainingQuantity.ShouldBe(1m);
        middle.RemainingQuantity.ShouldBe(1m);
    }

    [Fact]
    public void Lots_of_equal_cost_are_taken_oldest_first()
    {
        RiaTaxLot newer = Lot(1, 1m, 100m, Now.AddDays(-5));
        RiaTaxLot older = Lot(2, 1m, 100m, Now.AddDays(-50));

        List<RiaRealisedGain> gains = Sell([newer, older], 1m, 120m);

        gains.ShouldHaveSingleItem().LotId.ShouldBe(2);
        gains[0].AcquiredAt.ShouldBe(older.AcquiredAt);
    }

    [Fact]
    public void A_sale_spanning_lots_closes_each_in_turn_and_leaves_the_rest()
    {
        RiaTaxLot a = Lot(1, 1m, 300m);
        RiaTaxLot b = Lot(2, 2m, 200m);
        RiaTaxLot c = Lot(3, 5m, 100m);

        List<RiaRealisedGain> gains = Sell([a, b, c], 2.5m, 250m);

        gains.Select(g => (g.LotId, g.Quantity)).ShouldBe([(1, 1m), (2, 1.5m)]);
        gains[0].ProceedsUsd.ShouldBe(250m);
        gains[0].CostUsd.ShouldBe(300m);
        gains[0].GainUsd.ShouldBe(-50m);
        gains[1].ProceedsUsd.ShouldBe(375m);
        gains[1].CostUsd.ShouldBe(300m);
        gains[1].GainUsd.ShouldBe(75m);
        (a.RemainingQuantity, b.RemainingQuantity, c.RemainingQuantity).ShouldBe((0m, 0.5m, 5m));
        gains.ShouldAllBe(g => g.FillId == 9 && g.ProposalId == 3 && g.AccountId == 1 && g.DisposedAt == Now);
    }

    [Fact]
    public void A_sale_larger_than_the_lots_records_the_remainder_as_one_gain_with_no_lot_and_no_profit()
    {
        RiaTaxLot only = Lot(1, 1m, 100m);

        List<RiaRealisedGain> gains = Sell([only], 1.5m, 200m);

        gains.Count.ShouldBe(2);
        gains[0].LotId.ShouldBe(1);
        RiaRealisedGain unknown = gains[1];
        unknown.LotId.ShouldBeNull();
        unknown.Quantity.ShouldBe(0.5m);
        unknown.ProceedsUsd.ShouldBe(100m);
        unknown.CostUsd.ShouldBe(100m);
        unknown.GainUsd.ShouldBe(0m);
        unknown.LongTerm.ShouldBeFalse();
    }

    [Fact]
    public void A_sale_with_no_lots_at_all_is_recorded_once_at_zero_gain()
    {
        List<RiaRealisedGain> gains = Sell([], 2m, 50m);

        gains.ShouldHaveSingleItem().GainUsd.ShouldBe(0m);
        gains[0].ProceedsUsd.ShouldBe(100m);
        gains[0].LotId.ShouldBeNull();
    }

    [Fact]
    public void Dust_worth_under_a_cent_is_not_a_sale_of_something_unknown()
    {
        RiaTaxLot only = Lot(1, 1m, 100m);

        // 0.00000001 BTC at 100,000 USD is 0.001 USD
        Sell([only], 1.00000001m, 100_000m).Count.ShouldBe(1);
    }

    [Fact]
    public void A_remainder_just_above_a_cent_is_recorded()
    {
        RiaTaxLot only = Lot(1, 1m, 100m);

        // 0.0002 at 100 = 0.02 USD
        List<RiaRealisedGain> gains = Sell([only], 1.0002m, 100m);

        gains.Count.ShouldBe(2);
        gains[1].LotId.ShouldBeNull();
    }

    [Fact]
    public void Lots_already_used_up_and_zero_quantity_sales_change_nothing()
    {
        RiaTaxLot empty = Lot(1, 1m, 500m);
        empty.RemainingQuantity = 0m;
        RiaTaxLot open = Lot(2, 1m, 100m);

        Sell([empty, open], 0m, 100m).ShouldBeEmpty();
        open.RemainingQuantity.ShouldBe(1m);
        Sell([empty, open], 1m, 100m).ShouldHaveSingleItem().LotId.ShouldBe(2);
    }

    [Fact]
    public void Long_term_starts_the_day_after_the_anniversary_of_the_purchase()
    {
        static DateTime Utc(int y, int m, int d, int h = 0, int min = 0) => new(y, m, d, h, min, 0, DateTimeKind.Utc);

        // across a leap day: 366 days have passed on the anniversary, and it is still short term
        TaxLotLedger.IsLongTerm(Utc(2023, 12, 9), Utc(2024, 12, 9)).ShouldBeFalse();
        TaxLotLedger.IsLongTerm(Utc(2023, 12, 9), Utc(2024, 12, 10)).ShouldBeTrue();
        // no leap day: 365 days on the anniversary
        TaxLotLedger.IsLongTerm(Utc(2025, 3, 14), Utc(2026, 3, 14)).ShouldBeFalse();
        TaxLotLedger.IsLongTerm(Utc(2025, 3, 14), Utc(2026, 3, 15)).ShouldBeTrue();
        // the time of day does not count, only the day
        TaxLotLedger.IsLongTerm(Utc(2025, 3, 14, 23, 59), Utc(2026, 3, 15, 0, 1)).ShouldBeTrue();
        TaxLotLedger.IsLongTerm(Utc(2025, 3, 14, 0, 1), Utc(2026, 3, 14, 23, 59)).ShouldBeFalse();
        // bought on 29 February: the anniversary is 28 February
        TaxLotLedger.IsLongTerm(Utc(2024, 2, 29), Utc(2025, 2, 28)).ShouldBeFalse();
        TaxLotLedger.IsLongTerm(Utc(2024, 2, 29), Utc(2025, 3, 1)).ShouldBeTrue();
        // bought on 28 February before a leap year: 28 February is the anniversary, the 29th is long term
        TaxLotLedger.IsLongTerm(Utc(2023, 2, 28), Utc(2024, 2, 28)).ShouldBeFalse();
        TaxLotLedger.IsLongTerm(Utc(2023, 2, 28), Utc(2024, 2, 29)).ShouldBeTrue();
        TaxLotLedger.IsLongTerm(Now.AddDays(-30), Now).ShouldBeFalse();
    }

    [Fact]
    public void A_disposal_marks_each_gain_by_its_own_lots_holding_period()
    {
        RiaTaxLot old = Lot(1, 1m, 300m, Now.AddDays(-400));
        RiaTaxLot recent = Lot(2, 1m, 200m, Now.AddDays(-20));

        List<RiaRealisedGain> gains = Sell([old, recent], 2m, 250m);

        gains.Single(g => g.LotId == 1).LongTerm.ShouldBeTrue();
        gains.Single(g => g.LotId == 2).LongTerm.ShouldBeFalse();
    }

    private static List<LotView> Views(decimal price, decimal threshold, params RiaTaxLot[] lots) =>
        TaxLotLedger.MarkHarvestable(lots.Select(l => TaxLotLedger.View(l, price, Now)), threshold);

    [Fact]
    public void View_alone_never_marks_a_lot_harvestable()
    {
        TaxLotLedger.View(Lot(1, 1m, 10_000m), 1m, Now).Harvestable.ShouldBeFalse();
    }

    [Theory]
    [InlineData(500, true)] // exactly the threshold
    [InlineData(501, true)]
    [InlineData(499.99, false)]
    public void An_asset_is_harvestable_at_or_beyond_the_threshold(double loss, bool expected)
    {
        List<LotView> views = Views(10_000m - (decimal)loss, 500m, Lot(1, 1m, 10_000m));

        views.ShouldHaveSingleItem().Harvestable.ShouldBe(expected);
        views[0].GainUsd.ShouldBe(-(decimal)loss);
    }

    [Fact]
    public void A_tiny_lot_is_harvested_along_with_a_big_one_of_the_same_asset()
    {
        // 0.005 BTC at 100k loses 200; 1 BTC at 90k loses 30,000 at a price of 60k. The small lot alone is under a 500 threshold.
        List<LotView> views = Views(60_000m, 500m, Lot(1, 0.005m, 100_000m), Lot(2, 1m, 90_000m));

        views.ShouldAllBe(v => v.Harvestable);
        Views(60_000m, 500m, Lot(1, 0.005m, 100_000m)).ShouldHaveSingleItem().Harvestable.ShouldBeFalse(); // 200 alone: not worth it
    }

    [Fact]
    public void Several_small_losses_that_add_up_to_the_threshold_are_all_harvestable()
    {
        RiaTaxLot[] lots = Enumerable.Range(1, 5).Select(i => Lot(i, 1m, 1_400m)).ToArray();

        List<LotView> views = Views(1_000m, 500m, lots); // each loses 400, together 2,000

        views.Count.ShouldBe(5);
        views.ShouldAllBe(v => v.Harvestable);
        Views(1_000m, 500m, lots[0]).Single().Harvestable.ShouldBeFalse();
    }

    [Fact]
    public void A_lot_in_profit_is_never_marked_even_when_its_asset_is_worth_harvesting()
    {
        List<LotView> views = Views(50_000m, 500m, Lot(1, 1m, 60_000m), Lot(2, 1m, 40_000m), Lot(3, 1m, 50_000m));

        views.Single(v => v.Id == 1).Harvestable.ShouldBeTrue();
        views.Single(v => v.Id == 2).Harvestable.ShouldBeFalse(); // a gain
        views.Single(v => v.Id == 3).Harvestable.ShouldBeFalse(); // break even
    }

    [Fact]
    public void Profits_do_not_offset_losses_when_judging_the_asset()
    {
        // 300 lost and 5,000 gained: the asset's losses are 300, under the threshold.
        List<LotView> views = Views(100m, 500m, Lot(1, 1m, 400m), Lot(2, 1m, 10m));

        views.ShouldAllBe(v => !v.Harvestable);
    }

    [Fact]
    public void The_threshold_is_judged_per_asset_not_across_assets()
    {
        List<LotView> views = TaxLotLedger.MarkHarvestable(
            [
                TaxLotLedger.View(Lot(1, 1m, 1_300m, asset: "BTC"), 1_000m, Now), // -300
                TaxLotLedger.View(Lot(2, 1m, 1_300m, asset: "ETH"), 1_000m, Now), // -300
            ],
            500m
        );

        views.ShouldAllBe(v => !v.Harvestable);
    }

    [Fact]
    public void A_lot_without_a_price_is_never_marked_and_does_not_count_towards_its_asset()
    {
        List<LotView> priced = TaxLotLedger.MarkHarvestable([TaxLotLedger.View(Lot(1, 1m, 10_000m), 0m, Now)], 500m);

        priced.ShouldHaveSingleItem().Harvestable.ShouldBeFalse();
        priced[0].GainUsd.ShouldBe(-10_000m);
    }

    [Fact]
    public void A_zero_threshold_marks_losses_but_never_gains_and_a_negative_one_is_its_magnitude()
    {
        Views(150m, 0m, Lot(1, 1m, 100m)).Single().Harvestable.ShouldBeFalse();
        Views(90m, 0m, Lot(1, 1m, 100m)).Single().Harvestable.ShouldBeTrue();
        Views(90m, -5m, Lot(1, 1m, 100m)).Single().Harvestable.ShouldBeTrue();
        Views(97m, -5m, Lot(1, 1m, 100m)).Single().Harvestable.ShouldBeFalse();
    }

    [Fact]
    public void View_values_the_remaining_quantity_only_and_reports_holding_period_and_percentage()
    {
        RiaTaxLot lot = Lot(1, 4m, 100m, Now.AddDays(-400));
        lot.RemainingQuantity = 1m;

        LotView view = TaxLotLedger.View(lot, 80m, Now);

        view.Quantity.ShouldBe(1m);
        view.CostUsd.ShouldBe(100m);
        view.ValueUsd.ShouldBe(80m);
        view.GainUsd.ShouldBe(-20m);
        view.GainPct.ShouldBe(-0.2m);
        view.LongTerm.ShouldBeTrue();
        view.DaysHeld.ShouldBe(400);
    }

    [Fact]
    public void Estimated_saving_uses_the_long_rate_for_long_term_losses_and_ignores_gains()
    {
        LotView longLoss = TaxLotLedger.View(Lot(1, 1m, 1_000m, Now.AddDays(-500)), 500m, Now);
        LotView shortLoss = TaxLotLedger.View(Lot(2, 1m, 1_000m, Now.AddDays(-10)), 800m, Now);
        LotView gain = TaxLotLedger.View(Lot(3, 1m, 100m), 5_000m, Now);

        decimal saving = TaxLotLedger.EstimatedSaving([longLoss, shortLoss, gain], shortTermRate: 0.40m, longTermRate: 0.10m);

        saving.ShouldBe(500m * 0.10m + 200m * 0.40m);
        TaxLotLedger.EstimatedSaving([gain], 0.4m, 0.1m).ShouldBe(0m);
        TaxLotLedger.EstimatedSaving([], 0.4m, 0.1m).ShouldBe(0m);
    }
}
