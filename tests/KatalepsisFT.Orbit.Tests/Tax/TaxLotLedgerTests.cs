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
    public void Long_term_is_strictly_more_than_365_days()
    {
        TaxLotLedger.IsLongTerm(Now.AddDays(-365), Now).ShouldBeFalse();
        TaxLotLedger.IsLongTerm(Now.AddDays(-365).AddMinutes(-1), Now).ShouldBeTrue();
        TaxLotLedger.IsLongTerm(Now.AddDays(-366), Now).ShouldBeTrue();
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

    [Theory]
    [InlineData(500, true)] // exactly the threshold
    [InlineData(501, true)]
    [InlineData(499.99, false)]
    public void View_flags_a_lot_harvestable_at_or_beyond_the_threshold(double loss, bool expected)
    {
        RiaTaxLot lot = Lot(1, 1m, 10_000m);

        LotView view = TaxLotLedger.View(lot, 10_000m - (decimal)loss, Now, 500m);

        view.Harvestable.ShouldBe(expected);
        view.GainUsd.ShouldBe(-(decimal)loss);
    }

    [Fact]
    public void View_never_flags_a_lot_without_a_price()
    {
        RiaTaxLot lot = Lot(1, 1m, 10_000m);

        LotView view = TaxLotLedger.View(lot, 0m, Now, 500m);

        view.Harvestable.ShouldBeFalse();
        view.ValueUsd.ShouldBe(0m);
        view.GainUsd.ShouldBe(-10_000m);
    }

    [Fact]
    public void View_never_flags_a_gain_even_with_a_zero_threshold_and_a_negative_threshold_is_its_magnitude()
    {
        TaxLotLedger.View(Lot(1, 1m, 100m), 150m, Now, 0m).Harvestable.ShouldBeFalse();
        TaxLotLedger.View(Lot(1, 1m, 100m), 90m, Now, -5m).Harvestable.ShouldBeTrue();
        TaxLotLedger.View(Lot(1, 1m, 100m), 97m, Now, -5m).Harvestable.ShouldBeFalse();
    }

    [Fact]
    public void View_values_the_remaining_quantity_only_and_reports_holding_period_and_percentage()
    {
        RiaTaxLot lot = Lot(1, 4m, 100m, Now.AddDays(-400));
        lot.RemainingQuantity = 1m;

        LotView view = TaxLotLedger.View(lot, 80m, Now, 5m);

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
        LotView longLoss = TaxLotLedger.View(Lot(1, 1m, 1_000m, Now.AddDays(-500)), 500m, Now, 0m);
        LotView shortLoss = TaxLotLedger.View(Lot(2, 1m, 1_000m, Now.AddDays(-10)), 800m, Now, 0m);
        LotView gain = TaxLotLedger.View(Lot(3, 1m, 100m), 5_000m, Now, 0m);

        decimal saving = TaxLotLedger.EstimatedSaving([longLoss, shortLoss, gain], shortTermRate: 0.40m, longTermRate: 0.10m);

        saving.ShouldBe(500m * 0.10m + 200m * 0.40m);
        TaxLotLedger.EstimatedSaving([gain], 0.4m, 0.1m).ShouldBe(0m);
        TaxLotLedger.EstimatedSaving([], 0.4m, 0.1m).ShouldBe(0m);
    }
}
