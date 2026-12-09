// Copied from Katalepsis Horizen.Ria.Tests/Execution/OrderBuilderTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

public class OrderBuilderTests
{
    private static readonly MarketSnapshot Market = new()
    {
        Prices = new Dictionary<string, decimal>
        {
            ["BTC"] = 50_000m,
            ["ETH"] = 2_500m,
            ["SOL"] = 150m,
            ["USDT"] = 1m,
        },
        OptionChain =
        [
            new OptionQuote("BTC-27NOV26-55000-C", "BTC", OptionRight.Call, 55_000m, new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc), 900m, 0.5m, 0.3m, 880m, 920m),
            new OptionQuote("BTC-27NOV26-45000-P", "BTC", OptionRight.Put, 45_000m, new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc), 700m, 0.5m, -0.25m, 680m, 720m),
            new OptionQuote("BTC-30OCT26-55000-C", "BTC", OptionRight.Call, 55_000m, new DateTime(2026, 10, 30, 8, 0, 0, DateTimeKind.Utc), 50m, 0.5m, 0.05m, 40m, 60m),
        ],
    };

    private static AccountValuation Value(Dictionary<string, decimal> spot, Dictionary<string, decimal>? perps = null, Dictionary<string, decimal>? options = null) =>
        AccountValuator.Value(
            new VenueHoldings
            {
                SpotQuantities = spot,
                PerpQuantities = perps ?? new Dictionary<string, decimal>(),
                OptionQuantities = options ?? new Dictionary<string, decimal>(),
            },
            Market,
            "USDT",
            new Dictionary<string, decimal> { ["BTC"] = 50_000m }
        );

    private static OrderBuildResult Build(AccountValuation valuation, TargetPortfolio target, decimal minTrade = 10m, Dictionary<WalletRole, RiaAccountWallet>? wallets = null) =>
        OrderBuilder.Build(
            new OrderBuildInput
            {
                Valuation = valuation,
                Target = target,
                Market = Market,
                MinTradeUsd = minTrade,
                Band = 0.02m,
                TwapMinutes = 30,
                CostBps = 10m,
                Wallets = wallets ?? new Dictionary<WalletRole, RiaAccountWallet>(),
            }
        );

    [Fact]
    public void Spot_orders_sell_before_buy_and_size_to_target()
    {
        AccountValuation valuation = Value(new() { ["USDT"] = 2_000m, ["SOL"] = 40m, ["ETH"] = 0.8m });
        valuation.NavUsd.ShouldBe(10_000m);

        OrderBuildResult result = Build(
            valuation,
            new TargetPortfolio { SpotWeights = new() { ["BTC"] = 0.5m, ["ETH"] = 0.3m, ["USDT"] = 0.2m } }
        );

        result.Orders.Select(o => (o.Symbol, o.Side)).ShouldBe(
            [("SOL/USDT", RiaOrderSide.Sell), ("BTC/USDT", RiaOrderSide.Buy), ("ETH/USDT", RiaOrderSide.Buy)]
        );
        result.Orders.Select(o => o.Sequence).ShouldBe([1, 2, 3]);
        result.Orders[0].Quantity.ShouldBe(40m); // full exit, nothing left behind
        result.Orders[1].Quantity.ShouldBe(0.1m);
        result.Orders[2].Quantity.ShouldBe(0.4m);
        result.Orders.ShouldAllBe(o => o.Style == ExecutionStyle.Twap && o.TwapMinutes == 30 && o.Instrument == InstrumentType.Spot);
        result.Orders[1].NotionalUsd.ShouldBe(5_000m);
        result.Orders[1].ReferencePrice.ShouldBe(50_000m);
        result.WeightsAfter["BTC"].ShouldBe(0.5m, 0.002m);
        result.WeightsAfter["USDT"].ShouldBe(0.2m, 0.002m);
        result.BandBreaches.ShouldBeEmpty();
    }

    [Fact]
    public void Fully_invested_target_scales_buys_so_costs_never_overdraw_cash()
    {
        AccountValuation valuation = Value(new() { ["USDT"] = 10_000m });

        OrderBuildResult result = Build(valuation, new TargetPortfolio { SpotWeights = new() { ["BTC"] = 0.6m, ["ETH"] = 0.4m, ["USDT"] = 0m } });

        result.Orders.Count.ShouldBe(2);
        result.CashAfterUsd.ShouldBeGreaterThanOrEqualTo(0m);
        result.CashAfterUsd.ShouldBeLessThan(1m);
        result.Orders.Sum(o => o.NotionalUsd).ShouldBe(10_000m / 1.001m, 0.05m);
        result.Orders.Single(o => o.BaseAsset == "BTC").NotionalUsd.ShouldBeGreaterThan(result.Orders.Single(o => o.BaseAsset == "ETH").NotionalUsd);
        result.BandBreaches.ShouldBeEmpty();
    }

    [Fact]
    public void Sell_proceeds_pay_for_buys_in_the_same_proposal()
    {
        AccountValuation valuation = Value(new() { ["USDT"] = 0m, ["SOL"] = 66.6666m }); // 10k in SOL, no cash

        OrderBuildResult result = Build(valuation, new TargetPortfolio { SpotWeights = new() { ["BTC"] = 1m } });

        result.Orders.Select(o => (o.BaseAsset, o.Side)).ShouldBe([("SOL", RiaOrderSide.Sell), ("BTC", RiaOrderSide.Buy)]);
        result.CashAfterUsd.ShouldBeGreaterThanOrEqualTo(0m);
        result.Orders[1].NotionalUsd.ShouldBeGreaterThan(9_900m);
    }

    [Fact]
    public void Orders_below_the_minimum_trade_are_skipped()
    {
        AccountValuation valuation = Value(new() { ["USDT"] = 5_004m, ["BTC"] = 0.0999m });

        OrderBuildResult result = Build(valuation, new TargetPortfolio { SpotWeights = new() { ["BTC"] = 0.5m, ["USDT"] = 0.5m } }, minTrade: 10m);

        result.Orders.ShouldBeEmpty(); // 0.0001 BTC = 5 USD < 10 USD
    }

    [Fact]
    public void Quantities_are_truncated_to_eight_decimals()
    {
        AccountValuation valuation = Value(new() { ["USDT"] = 10_000m });

        OrderBuildResult result = Build(valuation, new TargetPortfolio { SpotWeights = new() { ["BTC"] = 0.333333333333m, ["USDT"] = 0.666666666667m } });

        RiaProposalOrder order = result.Orders.Single();
        order.Quantity.ShouldBe(0.06666666m);
        decimal.Round(order.Quantity, 8).ShouldBe(order.Quantity);
    }

    [Fact]
    public void Missing_price_for_a_target_asset_is_reported_and_no_order_built()
    {
        AccountValuation valuation = Value(new() { ["USDT"] = 10_000m });

        OrderBuildResult result = Build(valuation, new TargetPortfolio { SpotWeights = new() { ["DOGE"] = 0.5m, ["USDT"] = 0.5m } });

        result.Orders.ShouldBeEmpty();
        result.MissingPrices.ShouldContain("DOGE");
    }

    [Fact]
    public void Perp_orders_come_after_spot_with_reductions_first()
    {
        AccountValuation valuation = Value(new() { ["USDT"] = 10_000m }, perps: new() { ["ETH"] = -2m });

        OrderBuildResult result = Build(
            valuation,
            new TargetPortfolio
            {
                SpotWeights = new() { ["BTC"] = 0.5m, ["USDT"] = 0.5m },
                PerpWeights = new() { ["BTC"] = -0.5m, ["ETH"] = -0.25m },
            },
            wallets: new() { [WalletRole.Perp] = ExecutionFixture.Link(9, 7, WalletRole.Perp), [WalletRole.Spot] = ExecutionFixture.Link(8, 7) }
        );

        result.Orders.Select(o => (o.Instrument, o.BaseAsset, o.Side)).ShouldBe(
            [(InstrumentType.Spot, "BTC", RiaOrderSide.Buy), (InstrumentType.Perp, "ETH", RiaOrderSide.Buy), (InstrumentType.Perp, "BTC", RiaOrderSide.Sell)]
        );
        RiaProposalOrder ethReduce = result.Orders[1];
        ethReduce.Quantity.ShouldBe(1m); // -2 ETH → -1 ETH (0.25 × 10 000 / 2 500)
        ethReduce.ReduceOnly.ShouldBeTrue();
        RiaProposalOrder btcShort = result.Orders[2];
        btcShort.Quantity.ShouldBe(0.1m);
        btcShort.ReduceOnly.ShouldBeFalse();
        btcShort.Leverage.ShouldBe(1);
        btcShort.Symbol.ShouldBe("BTC-PERP");
        btcShort.WalletId.ShouldBe(9);
        btcShort.MarketCode.ShouldBe(7);
        result.Orders[0].WalletId.ShouldBe(8);
        result.PerpQuantitiesAfter["BTC"].ShouldBe(-0.1m);
    }

    [Fact]
    public void Option_closes_and_rolls_come_before_opens()
    {
        AccountValuation valuation = Value(new() { ["USDT"] = 5_000m, ["BTC"] = 0.1m }, options: new() { ["BTC-30OCT26-55000-C"] = -0.1m });

        OrderBuildResult result = Build(
            valuation,
            new TargetPortfolio
            {
                SpotWeights = new() { ["BTC"] = 0.5m, ["USDT"] = 0.5m },
                OptionLegs =
                [
                    new OptionLegTarget("BTC", OptionRight.Call, 55_000m, new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc), -0.1m, "BTC-27NOV26-55000-C", "covered_call"),
                ],
            }
        );

        result.Orders.Select(o => (o.Symbol, o.Side, o.ReduceOnly)).ShouldBe(
            [("BTC-30OCT26-55000-C", RiaOrderSide.Buy, true), ("BTC-27NOV26-55000-C", RiaOrderSide.Sell, false)]
        );
        RiaProposalOrder open = result.Orders[1];
        open.Instrument.ShouldBe(InstrumentType.Option);
        open.OptionRight.ShouldBe(OptionRight.Call);
        open.Strike.ShouldBe(55_000m);
        open.ReferencePrice.ShouldBe(900m);
        result.UncoveredShortOptions.ShouldBeEmpty(); // 0.1 BTC spot covers the 0.1 sold call
    }

    [Fact]
    public void Uncovered_short_calls_and_puts_are_reported()
    {
        AccountValuation valuation = Value(new() { ["USDT"] = 10_000m });

        OrderBuildResult result = Build(
            valuation,
            new TargetPortfolio
            {
                SpotWeights = new() { ["USDT"] = 1m },
                OptionLegs =
                [
                    new OptionLegTarget("BTC", OptionRight.Call, 55_000m, new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc), -0.1m, "BTC-27NOV26-55000-C", "covered_call"),
                    new OptionLegTarget("BTC", OptionRight.Put, 45_000m, new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc), -0.3m, "BTC-27NOV26-45000-P", "cash_secured_put"),
                ],
            }
        );

        result.UncoveredShortOptions.Count.ShouldBe(2);
        result.UncoveredShortOptions.ShouldContain(s => s.Contains("sold calls on BTC"));
        result.UncoveredShortOptions.ShouldContain(s => s.Contains("sold puts"));
    }

    [Fact]
    public void Cash_secured_put_within_cash_is_covered()
    {
        AccountValuation valuation = Value(new() { ["USDT"] = 10_000m });

        OrderBuildResult result = Build(
            valuation,
            new TargetPortfolio
            {
                SpotWeights = new() { ["USDT"] = 1m },
                OptionLegs =
                [
                    new OptionLegTarget("BTC", OptionRight.Put, 45_000m, new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc), -0.2m, "BTC-27NOV26-45000-P", "cash_secured_put"),
                ],
            }
        );

        result.Orders.Single().Side.ShouldBe(RiaOrderSide.Sell);
        result.UncoveredShortOptions.ShouldBeEmpty(); // 0.2 × 45 000 = 9 000 ≤ 10 000 + premium
    }

    [Fact]
    public void Option_instrument_names_round_trip()
    {
        string name = OptionInstrumentNames.Format("btc", new DateTime(2026, 12, 25, 8, 0, 0, DateTimeKind.Utc), 120_000m, OptionRight.Call);
        name.ShouldBe("BTC-25DEC26-120000-C");
        OptionInstrumentNames.Parsed parsed = OptionInstrumentNames.TryParse(name).ShouldNotBeNull();
        parsed.Underlying.ShouldBe("BTC");
        parsed.Strike.ShouldBe(120_000m);
        parsed.Right.ShouldBe(OptionRight.Call);
        parsed.Expiry.ShouldBe(new DateTime(2026, 12, 25, 8, 0, 0, DateTimeKind.Utc));
        OptionInstrumentNames.TryParse("BTC_USDC-5JAN27-90000-P").ShouldNotBeNull().SettlementAsset.ShouldBe("USDC");
        OptionInstrumentNames.TryParse("BTCUSDT").ShouldBeNull();
    }
}
