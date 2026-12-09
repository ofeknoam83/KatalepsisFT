// Copied from Katalepsis Horizen.Ria.Tests/Engine/OptionSleeveTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Sleeves;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Engine;

public class OptionSleeveTests
{
    private static readonly DateTime AsOf = EngineTestData.AsOf;

    [Fact]
    public void Covered_call_sells_coverage_times_spot_quantity_at_the_chain_strike_and_expiry()
    {
        List<OptionQuote> chain = EngineTestData.Chain("BTC", 100_000m, 1_000m, 0.55, AsOf, 3, 25, 31, 60);
        ModelDefinition definition = Covered(OptionStrategies.CoveredCall, coverage: 0.5m);

        TargetPortfolio target = new CoveredCallCalculator().Calculate(definition, Market(chain), EngineTestData.Account(nav: 1_000_000m));

        OptionLegTarget leg = target.OptionLegs.ShouldHaveSingleItem();
        leg.Right.ShouldBe(OptionRight.Call);
        leg.Strike.ShouldBe(110_000m);
        leg.Expiry.ShouldBe(AsOf.Date.AddDays(31).AddHours(8));
        leg.Quantity.ShouldBe(-5m);
        leg.InstrumentName.ShouldBe(chain.First(q => q.Strike == 110_000m && q.Right == OptionRight.Call && q.Expiry == leg.Expiry).InstrumentName);
        target.Explanation["option_expiry_source"].ShouldBe("chain");
    }

    [Fact]
    public void Strike_by_delta_takes_precedence_when_the_chain_has_deltas()
    {
        List<OptionQuote> chain = EngineTestData.Chain("BTC", 100_000m, 1_000m, 0.55, AsOf, 30);
        ModelDefinition definition = Covered(OptionStrategies.CoveredCall);
        definition.Options!.CallDelta = 0.20m;

        TargetPortfolio target = new CoveredCallCalculator().Calculate(definition, Market(chain), EngineTestData.Account());

        OptionLegTarget leg = target.OptionLegs.ShouldHaveSingleItem();
        decimal bestDelta = chain
            .Where(q => q.Right == OptionRight.Call)
            .OrderBy(q => Math.Abs(q.Delta!.Value - 0.20m))
            .First()
            .Strike;
        leg.Strike.ShouldBe(bestDelta);
        target.Explanation["option_call_strike"].ShouldContain("delta");
    }

    [Fact]
    public void Without_a_chain_expiry_is_a_synthetic_last_friday_and_strikes_use_deribit_increments()
    {
        ModelDefinition definition = Covered(OptionStrategies.CoveredCall);
        MarketSnapshot market = Market([], prices: new() { ["BTC"] = 101_234m });

        TargetPortfolio target = new CoveredCallCalculator().Calculate(definition, market, EngineTestData.Account());

        OptionLegTarget leg = target.OptionLegs.ShouldHaveSingleItem();
        leg.Expiry.ShouldBe(new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc));
        leg.Expiry.DayOfWeek.ShouldBe(DayOfWeek.Friday);
        leg.Strike.ShouldBe(111_000m);
        leg.InstrumentName.ShouldBe("BTC-27NOV26-111000-C");
        target.Explanation["option_expiry_source"].ShouldBe("synthetic (no chain)");
    }

    [Theory]
    [InlineData("BTC", 123_456, 123_000)]
    [InlineData("ETH", 4_321, 4_300)]
    [InlineData("ETH", 4_330, 4_350)]
    [InlineData("SOL", 213, 215)]
    [InlineData("XRP", 2.53, 2.55)]
    public void Strike_rounding(string underlying, decimal value, decimal expected)
    {
        OptionChainTools.RoundStrike(underlying, value).ShouldBe(expected);
    }

    [Fact]
    public void Instrument_names_follow_deribit()
    {
        var expiry = new DateTime(2026, 12, 25, 8, 0, 0, DateTimeKind.Utc);

        OptionChainTools.InstrumentName("BTC", expiry, 120_000m, OptionRight.Call).ShouldBe("BTC-25DEC26-120000-C");
        OptionChainTools.InstrumentName("eth", new DateTime(2027, 1, 1, 8, 0, 0, DateTimeKind.Utc), 3_500m, OptionRight.Put).ShouldBe("ETH-1JAN27-3500-P");
        OptionChainTools.InstrumentName("XRP", expiry, 2.5m, OptionRight.Put).ShouldBe("XRP_USDC-25DEC26-2d5-P");
    }

    [Fact]
    public void Existing_legs_are_kept_until_the_roll_window_then_rolled()
    {
        List<OptionQuote> chain = EngineTestData.Chain("BTC", 100_000m, 1_000m, 0.55, AsOf, 31);
        ModelDefinition definition = Covered(OptionStrategies.CoveredCall);
        var farExpiry = AsOf.Date.AddDays(10).AddHours(8);
        var held = new OptionPositionState("BTC-6NOV26-105000-C", "BTC", OptionRight.Call, 105_000m, farExpiry, -10m);

        TargetPortfolio kept = new CoveredCallCalculator().Calculate(definition, Market(chain), EngineTestData.Account(options: [held]));

        OptionLegTarget keptLeg = kept.OptionLegs.ShouldHaveSingleItem();
        keptLeg.InstrumentName.ShouldBe(held.InstrumentName);
        keptLeg.Strike.ShouldBe(105_000m);
        kept.Explanation["option_roll"].ShouldStartWith("hold");

        OptionPositionState expiring = held with { Expiry = AsOf.AddDays(1) };
        TargetPortfolio rolled = new CoveredCallCalculator().Calculate(definition, Market(chain), EngineTestData.Account(options: [expiring]));

        OptionLegTarget rolledLeg = rolled.OptionLegs.ShouldHaveSingleItem();
        rolledLeg.Expiry.ShouldBe(AsOf.Date.AddDays(31).AddHours(8));
        rolledLeg.Strike.ShouldBe(110_000m);
        rolled.Explanation["option_roll"].ShouldStartWith("roll");
    }

    [Fact]
    public void Collar_buys_the_put_and_sells_the_covered_call()
    {
        ModelDefinition definition = Covered(OptionStrategies.Collar);
        definition.Options!.PutMoneyness = 0.8m;
        definition.Options.CallMoneyness = 1.2m;
        definition.Options.TenorDays = 90;

        TargetPortfolio target = new CollarCalculator().Calculate(definition, Market([]), EngineTestData.Account());

        target.OptionLegs.Count.ShouldBe(2);
        OptionLegTarget put = target.OptionLegs.Single(l => l.Right == OptionRight.Put);
        OptionLegTarget call = target.OptionLegs.Single(l => l.Right == OptionRight.Call);
        put.Strike.ShouldBe(80_000m);
        put.Quantity.ShouldBe(10m);
        call.Strike.ShouldBe(120_000m);
        call.Quantity.ShouldBe(-10m);
        OptionCover.Violations(target, 1_000_000m, Market([]), "USDC").ShouldBeEmpty();
    }

    [Fact]
    public void Buffer_put_spread_is_financed_by_the_call_with_near_zero_net_premium()
    {
        ModelDefinition definition = Covered(OptionStrategies.Buffer);
        definition.Options!.PutMoneyness = 1.0m;
        definition.Options.BufferFloorMoneyness = 0.85m;
        definition.Options.TenorDays = 90;
        MarketSnapshot market = Market([]);

        TargetPortfolio target = new BufferCalculator().Calculate(definition, market, EngineTestData.Account());

        target.OptionLegs.Count.ShouldBe(3);
        OptionLegTarget longPut = target.OptionLegs.Single(l => l.Right == OptionRight.Put && l.Quantity > 0m);
        OptionLegTarget shortPut = target.OptionLegs.Single(l => l.Right == OptionRight.Put && l.Quantity < 0m);
        OptionLegTarget call = target.OptionLegs.Single(l => l.Right == OptionRight.Call);
        longPut.Strike.ShouldBe(100_000m);
        shortPut.Strike.ShouldBe(85_000m);
        call.Strike.ShouldBeGreaterThan(100_000m);
        call.Quantity.ShouldBe(-longPut.Quantity);

        decimal debit = Premium(market, OptionRight.Put, 100_000m, longPut.Expiry) - Premium(market, OptionRight.Put, 85_000m, longPut.Expiry);
        decimal credit = Premium(market, OptionRight.Call, call.Strike, call.Expiry);
        Math.Abs(credit - debit).ShouldBeLessThan(debit * 0.1m);
        OptionCover.Violations(target, 1_000_000m, market, "USDC").ShouldBeEmpty();
    }

    [Fact]
    public void Cash_secured_put_never_sells_more_than_cash_over_strike()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("USDC", 1m));
        definition.Options = new OptionSleeve { Strategy = OptionStrategies.CashSecuredPut, Underlying = "BTC", PutMoneyness = 0.9m, TenorDays = 30 };
        MarketSnapshot market = Market([]);

        TargetPortfolio target = new CashSecuredPutCalculator().Calculate(definition, market, EngineTestData.Account(nav: 500_000m));

        OptionLegTarget leg = target.OptionLegs.ShouldHaveSingleItem();
        leg.Strike.ShouldBe(90_000m);
        (-leg.Quantity * leg.Strike).ShouldBeLessThanOrEqualTo(500_000m);
        leg.Quantity.ShouldBe(-Math.Round(500_000m / 90_000m, 8, MidpointRounding.ToZero));
        OptionCover.Violations(target, 500_000m, market, "USDC").ShouldBeEmpty();
    }

    [Fact]
    public void Tail_hedge_is_limited_by_the_premium_budget()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.5m), ("ETH", 0.25m), ("SOL", 0.1m), ("USDC", 0.15m));
        definition.Options = new OptionSleeve
        {
            Strategy = OptionStrategies.TailHedge,
            Underlying = "BTC",
            PutMoneyness = 0.75m,
            TenorDays = 90,
            BudgetPerYear = 0.01m,
        };
        MarketSnapshot market = Market([]);

        TargetPortfolio target = new TailHedgeCalculator().Calculate(definition, market, EngineTestData.Account());

        OptionLegTarget leg = target.OptionLegs.ShouldHaveSingleItem();
        leg.Quantity.ShouldBeGreaterThan(0m);
        leg.Quantity.ShouldBeLessThanOrEqualTo(5m);
        decimal premium = Premium(market, OptionRight.Put, leg.Strike, leg.Expiry);
        decimal days = (decimal)(leg.Expiry - AsOf).TotalDays;
        (leg.Quantity * premium).ShouldBeLessThanOrEqualTo(0.01m * 1_000_000m * days / 365m + 0.01m);
    }

    [Fact]
    public void Tail_hedge_with_a_near_worthless_kept_put_holds_the_full_quantity_instead_of_overflowing()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.5m), ("USDC", 0.5m));
        definition.Options = new OptionSleeve
        {
            Strategy = OptionStrategies.TailHedge,
            Underlying = "BTC",
            PutMoneyness = 0.75m,
            TenorDays = 90,
            BudgetPerYear = 0.01m,
        };
        DateTime expiry = AsOf.Date.AddDays(10).AddHours(8);
        string name = OptionChainTools.InstrumentName("BTC", expiry, 40_000m, OptionRight.Put);
        var held = new OptionPositionState(name, "BTC", OptionRight.Put, 40_000m, expiry, 5m);
        // Far out of the money and close to expiry: the mark is tiny but positive, so budget / premium exceeds decimal.
        var quote = new OptionQuote(name, "BTC", OptionRight.Put, 40_000m, expiry, 0.0000000000000000000000000001m, 0.5m, 0m, null, null);

        TargetPortfolio target = new TailHedgeCalculator().Calculate(definition, Market([quote]), EngineTestData.Account(options: [held]));

        OptionLegTarget leg = target.OptionLegs.ShouldHaveSingleItem();
        leg.InstrumentName.ShouldBe(name);
        leg.Quantity.ShouldBe(5m);
    }

    [Fact]
    public void No_spot_position_means_no_sold_calls()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("ETH", 1m));
        definition.Options = new OptionSleeve { Strategy = OptionStrategies.CoveredCall, Underlying = "BTC", CallMoneyness = 1.1m };

        TargetPortfolio target = new CoveredCallCalculator().Calculate(definition, Market([]), EngineTestData.Account());

        target.OptionLegs.ShouldBeEmpty();
        target.Explanation["option_note"].ShouldContain("covered");
    }

    [Fact]
    public void Cover_check_flags_naked_short_options()
    {
        var target = new TargetPortfolio
        {
            SpotWeights = new() { ["BTC"] = 0.5m, ["USDC"] = 0.5m },
            OptionLegs =
            [
                new OptionLegTarget("BTC", OptionRight.Call, 110_000m, AsOf.AddDays(30), -6m, null, "covered_call"),
                new OptionLegTarget("BTC", OptionRight.Put, 90_000m, AsOf.AddDays(30), -6m, null, "cash_secured_put"),
            ],
        };

        List<string> violations = OptionCover.Violations(target, 1_000_000m, Market([]), "USDC");

        violations.Count.ShouldBe(2);
    }

    [Fact]
    public void Synthetic_expiry_is_the_last_friday_closest_to_the_tenor()
    {
        OptionChainTools.SyntheticExpiry(AsOf, 90, 2).ShouldBe(new DateTime(2027, 1, 29, 8, 0, 0, DateTimeKind.Utc));
        OptionChainTools.LastFriday(new DateTime(2026, 10, 1)).ShouldBe(new DateTime(2026, 10, 30, 8, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void Black_scholes_satisfies_put_call_parity()
    {
        double call = BlackScholes.Price(OptionRight.Call, 100_000, 110_000, 0.25, 0.6);
        double put = BlackScholes.Price(OptionRight.Put, 100_000, 110_000, 0.25, 0.6);

        (call - put).ShouldBe(100_000d - 110_000d, 1e-3);
        BlackScholes.NormalCdf(0).ShouldBe(0.5, 1e-9);
    }

    private static ModelDefinition Covered(string strategy, decimal coverage = 1m)
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 1m));
        definition.Options = new OptionSleeve
        {
            Strategy = strategy,
            Underlying = "BTC",
            CallMoneyness = 1.10m,
            TenorDays = 30,
            Coverage = coverage,
        };
        return definition;
    }

    private static MarketSnapshot Market(List<OptionQuote> chain, Dictionary<string, decimal>? prices = null)
    {
        MarketSnapshot snapshot = EngineTestData.Snapshot(chain: chain);
        if (prices is null)
        {
            var fixedPrices = snapshot.Prices.ToDictionary(kv => kv.Key, kv => kv.Value);
            fixedPrices["BTC"] = 100_000m;
            return With(snapshot, fixedPrices);
        }

        var merged = snapshot.Prices.ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach ((string asset, decimal price) in prices)
        {
            merged[asset] = price;
        }

        return With(snapshot, merged);
    }

    private static MarketSnapshot With(MarketSnapshot snapshot, Dictionary<string, decimal> prices) =>
        new()
        {
            AsOf = snapshot.AsOf,
            Prices = prices,
            DailyCloses = snapshot.DailyCloses,
            MarketCaps = snapshot.MarketCaps,
            FundingAnnualized = snapshot.FundingAnnualized,
            OptionChain = snapshot.OptionChain,
            VolatilityIndex = snapshot.VolatilityIndex,
        };

    private static decimal Premium(MarketSnapshot market, OptionRight right, decimal strike, DateTime expiry) =>
        OptionChainTools.Premium(market, "BTC", right, strike, expiry, market.Prices["BTC"], out _);
}
