// Copied from Katalepsis Horizen.Ria.Tests/Engine/SpotCalculatorTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Calculators;
using KatalepsisFT.Orbit.Engine.Common;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Engine;

public class SpotCalculatorTests
{
    [Fact]
    public void Static_returns_the_definition_weights_with_cash()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.5m), ("ETH", 0.25m), ("SOL", 0.10m), ("USDC", 0.15m));

        TargetPortfolio target = new StaticCalculator().Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account());

        target.ShouldBeValid();
        target.Weight("BTC").ShouldBe(0.5m);
        target.Weight("USDC").ShouldBe(0.15m);
    }

    [Fact]
    public void Static_without_a_cash_weight_still_sums_to_one()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.6m), ("ETH", 0.3m));

        TargetPortfolio target = new StaticCalculator().Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account());

        target.ShouldBeValid();
        target.Weight("USDC").ShouldBe(0.1m);
    }

    [Theory]
    [InlineData(0.77, 0.23, false)]
    [InlineData(0.86, 0.14, true)]
    public void Threshold_trades_only_outside_the_band(decimal btc, decimal eth, bool due)
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.8m), ("ETH", 0.2m));
        definition.Rule = ModelRules.Threshold;
        definition.Rebalance.Band = 0.05m;
        AccountState account = EngineTestData.Account(spot: new Dictionary<string, decimal> { ["BTC"] = btc, ["ETH"] = eth });

        TargetPortfolio target = new ThresholdCalculator().Calculate(definition, EngineTestData.Snapshot(), account);

        target.RebalanceDue.ShouldBe(due);
        target.Weight("BTC").ShouldBe(0.8m);
    }

    [Fact]
    public void Vol_target_scales_risky_weights_when_the_basket_is_too_volatile()
    {
        var closes = new Dictionary<string, List<decimal>>
        {
            ["BTC"] = EngineTestData.Walk(100_000m, 60, 0, 0.06, 1),
            ["ETH"] = EngineTestData.Walk(4_000m, 60, 0, 0.07, 2),
        };
        ModelDefinition definition = Rule(ModelRules.VolTarget, ("targetVol", 0.40m), ("window", 30m));
        definition.Weights = new Dictionary<string, decimal> { ["BTC"] = 0.6m, ["ETH"] = 0.3m, ["USDC"] = 0.1m };

        TargetPortfolio target = new VolTargetCalculator().Calculate(definition, EngineTestData.Snapshot(closes), EngineTestData.Account());

        target.ShouldBeValid();
        decimal scale = target.Weight("BTC") / 0.6m;
        scale.ShouldBeLessThan(1m);
        (target.Weight("ETH") / 0.3m).ShouldBe(scale, 1e-8m);
        double vol = VolTargetCalculator.BasketVol(EngineTestData.Snapshot(closes), new Dictionary<string, decimal> { ["BTC"] = 0.6m, ["ETH"] = 0.3m }, 30);
        ((double)scale).ShouldBe(0.40 / vol, 1e-6);
    }

    [Fact]
    public void Vol_target_keeps_full_weights_when_calm_or_without_history()
    {
        var calm = new Dictionary<string, List<decimal>> { ["BTC"] = EngineTestData.Walk(100_000m, 60, 0, 0.005, 3) };
        var shortHistory = new Dictionary<string, List<decimal>> { ["BTC"] = EngineTestData.Walk(100_000m, 10, 0, 0.1, 3) };
        ModelDefinition definition = Rule(ModelRules.VolTarget, ("targetVol", 0.40m), ("window", 30m));
        definition.Weights = new Dictionary<string, decimal> { ["BTC"] = 0.9m, ["USDC"] = 0.1m };

        new VolTargetCalculator().Calculate(definition, EngineTestData.Snapshot(calm), EngineTestData.Account()).Weight("BTC").ShouldBe(0.9m);
        new VolTargetCalculator().Calculate(definition, EngineTestData.Snapshot(shortHistory), EngineTestData.Account()).Weight("BTC").ShouldBe(0.9m);
    }

    [Fact]
    public void Trend_ma_holds_in_uptrend_and_moves_to_cash_in_downtrend()
    {
        var closes = new Dictionary<string, List<decimal>>
        {
            ["BTC"] = EngineTestData.Line(50_000m, 100_000m, 150),
            ["ETH"] = EngineTestData.Line(6_000m, 3_000m, 150),
        };
        ModelDefinition definition = Rule(ModelRules.TrendMa, ("fast", 20m), ("slow", 100m));
        definition.Weights = new Dictionary<string, decimal> { ["BTC"] = 0.5m, ["ETH"] = 0.5m };

        TargetPortfolio target = new TrendMaCalculator().Calculate(definition, EngineTestData.Snapshot(closes), EngineTestData.Account());

        target.ShouldBeValid();
        target.Weight("BTC").ShouldBe(0.5m);
        target.Weight("ETH").ShouldBe(0m);
        target.Weight("USDC").ShouldBe(0.5m);
        target.Explanation["eth_trend"].ShouldBe("down (cash)");
    }

    [Fact]
    public void Trend_ma_with_a_single_window_compares_close_to_sma()
    {
        var closes = new Dictionary<string, List<decimal>> { ["BTC"] = EngineTestData.Line(100_000m, 80_000m, 40) };
        ModelDefinition definition = Rule(ModelRules.TrendMa, ("window", 30m));
        definition.Weights = new Dictionary<string, decimal> { ["BTC"] = 1m };

        new TrendMaCalculator().Calculate(definition, EngineTestData.Snapshot(closes), EngineTestData.Account()).Weight("USDC").ShouldBe(1m);
    }

    [Fact]
    public void Dual_momentum_picks_the_top_positive_assets_and_leaves_empty_slots_in_cash()
    {
        var closes = new Dictionary<string, List<decimal>>
        {
            ["BTC"] = EngineTestData.Line(80_000m, 100_000m, 100),
            ["ETH"] = EngineTestData.Line(2_000m, 4_000m, 100),
            ["SOL"] = EngineTestData.Line(300m, 200m, 100),
            ["LINK"] = EngineTestData.Line(25m, 20m, 100),
        };
        ModelDefinition definition = Rule(ModelRules.DualMomentum, ("lookback", 90m), ("topN", 3m), ("slot", 0.25m));
        definition.Universe = ["BTC", "ETH", "SOL", "LINK"];

        TargetPortfolio target = new DualMomentumCalculator().Calculate(definition, EngineTestData.Snapshot(closes), EngineTestData.Account());

        target.ShouldBeValid();
        target.Weight("ETH").ShouldBe(0.25m);
        target.Weight("BTC").ShouldBe(0.25m);
        target.Weight("SOL").ShouldBe(0m);
        target.Weight("USDC").ShouldBe(0.5m);
        target.Explanation["selected"].ShouldBe("ETH, BTC");
    }

    [Fact]
    public void Dual_momentum_defaults_the_slot_to_risky_weight_over_top_n()
    {
        var closes = new Dictionary<string, List<decimal>>
        {
            ["BTC"] = EngineTestData.Line(80_000m, 100_000m, 100),
            ["ETH"] = EngineTestData.Line(2_000m, 4_000m, 100),
        };
        ModelDefinition definition = Rule(ModelRules.DualMomentum, ("lookback", 90m), ("topN", 2m), ("riskyWeight", 0.7m));
        definition.Universe = ["BTC", "ETH"];

        TargetPortfolio target = new DualMomentumCalculator().Calculate(definition, EngineTestData.Snapshot(closes), EngineTestData.Account());

        target.Weight("BTC").ShouldBe(0.35m);
        target.Weight("USDC").ShouldBe(0.3m);
    }

    [Fact]
    public void Risk_parity_weights_are_inverse_to_volatility()
    {
        var closes = new Dictionary<string, List<decimal>>
        {
            ["BTC"] = EngineTestData.Walk(100_000m, 60, 0, 0.02, 11),
            ["SOL"] = EngineTestData.Walk(200m, 60, 0, 0.06, 12),
        };
        ModelDefinition definition = Rule(ModelRules.RiskParity, ("window", 30m), ("riskyWeight", 0.7m));
        definition.Universe = ["BTC", "SOL"];
        MarketSnapshot market = EngineTestData.Snapshot(closes);

        TargetPortfolio target = new RiskParityCalculator().Calculate(definition, market, EngineTestData.Account());

        target.ShouldBeValid();
        (target.Weight("BTC") + target.Weight("SOL")).ShouldBe(0.7m, 1e-8m);
        double btcVol = Indicators.RealizedVol(closes["BTC"], 30);
        double solVol = Indicators.RealizedVol(closes["SOL"], 30);
        ((double)(target.Weight("BTC") / target.Weight("SOL"))).ShouldBe(solVol / btcVol, 1e-6);
    }

    [Fact]
    public void Risk_parity_falls_back_to_equal_weights_without_history()
    {
        var closes = new Dictionary<string, List<decimal>> { ["BTC"] = [1m, 2m], ["SOL"] = [1m, 2m] };
        ModelDefinition definition = Rule(ModelRules.RiskParity, ("window", 30m), ("riskyWeight", 0.7m));
        definition.Universe = ["BTC", "SOL"];

        TargetPortfolio target = new RiskParityCalculator().Calculate(definition, EngineTestData.Snapshot(closes), EngineTestData.Account());

        target.Weight("BTC").ShouldBe(0.35m);
        target.Weight("SOL").ShouldBe(0.35m);
    }

    [Fact]
    public void Min_variance_is_capped_scaled_and_prefers_the_calm_asset()
    {
        var closes = new Dictionary<string, List<decimal>>
        {
            ["BTC"] = EngineTestData.Walk(100_000m, 80, 0, 0.01, 21),
            ["ETH"] = EngineTestData.Walk(4_000m, 80, 0, 0.04, 22),
            ["SOL"] = EngineTestData.Walk(200m, 80, 0, 0.06, 23),
        };
        ModelDefinition definition = Rule(ModelRules.MinVariance, ("window", 60m), ("cap", 0.5m), ("riskyWeight", 0.7m));
        definition.Universe = ["BTC", "ETH", "SOL"];

        TargetPortfolio target = new MinVarianceCalculator().Calculate(definition, EngineTestData.Snapshot(closes), EngineTestData.Account());

        target.ShouldBeValid();
        target.Weight("USDC").ShouldBe(0.3m, 1e-8m);
        target.Weight("BTC").ShouldBe(0.35m, 1e-6m);
        target.Weight("BTC").ShouldBeLessThanOrEqualTo(0.35m);
        target.Weight("ETH").ShouldBeGreaterThan(target.Weight("SOL"));
    }

    [Fact]
    public void Min_variance_uses_equal_weights_while_the_window_is_not_full()
    {
        var closes = new Dictionary<string, List<decimal>> { ["BTC"] = EngineTestData.Line(1m, 2m, 20), ["ETH"] = EngineTestData.Line(1m, 2m, 20) };
        ModelDefinition definition = Rule(ModelRules.MinVariance, ("window", 60m), ("cap", 0.5m), ("riskyWeight", 0.7m));
        definition.Universe = ["BTC", "ETH"];

        TargetPortfolio target = new MinVarianceCalculator().Calculate(definition, EngineTestData.Snapshot(closes), EngineTestData.Account());

        target.Weight("BTC").ShouldBe(0.35m);
        target.Explanation.ShouldContainKey("note");
    }

    [Fact]
    public void Overlay_alone_needs_the_engine_to_resolve_its_base()
    {
        var definition = new ModelDefinition { Rule = ModelRules.Overlay, BaseModelCode = "core-balanced" };

        Should.Throw<EngineDataException>(() => new OverlayCalculator().Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account()));
    }

    private static ModelDefinition Rule(string rule, params (string Name, decimal Value)[] parameters) =>
        new() { Rule = rule, Parameters = parameters.ToDictionary(p => p.Name, p => p.Value) };
}
