// Copied from Katalepsis Horizen.Ria.Tests/Engine/TargetEngineTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Engine.Common;
using KatalepsisFT.Orbit.Engine.Sleeves;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Engine;

public class TargetEngineTests
{
    private static readonly TargetEngine Engine = TargetEngine.CreateDefault(new ModelCatalogue());

    [Fact]
    public void Supports_every_rule_and_sleeve_key()
    {
        Engine.SupportedKeys.ShouldBe(
            [
                "dual_momentum", "index", "min_variance", "option:buffer", "option:cash_secured_put", "option:collar",
                "option:covered_call", "option:tail_hedge", "overlay", "perp:basis", "perp:drawdown_hedge",
                "perp:funding_overlay", "perp:trend_hedge", "risk_parity", "static", "threshold", "trend_ma", "vol_target",
            ],
            ignoreOrder: true
        );
    }

    [Fact]
    public void Unknown_rule_or_sleeve_fails_with_the_supported_keys()
    {
        var unknown = new ModelDefinition { Rule = "magic" };
        Should.Throw<NotSupportedException>(() => Engine.Calculate(unknown, EngineTestData.Snapshot(), EngineTestData.Account()))
            .Message.ShouldContain("static");

        ModelDefinition sleeve = EngineTestData.StaticDefinition(("BTC", 1m));
        sleeve.Perp = new PerpSleeve { Mode = "long_short_momentum" };
        Should.Throw<NotSupportedException>(() => Engine.Calculate(sleeve, EngineTestData.Snapshot(), EngineTestData.Account()));
    }

    [Fact]
    public void Max_weight_per_asset_moves_the_excess_to_cash_before_the_sleeves()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.8m), ("ETH", 0.2m));
        definition.Constraints.MaxWeightPerAsset = 0.5m;
        definition.Perp = new PerpSleeve { Mode = PerpModes.Basis, Assets = ["BTC"] };

        TargetPortfolio target = Engine.Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account());

        target.ShouldBeValid();
        target.Weight("BTC").ShouldBe(0.5m);
        target.Weight("USDC").ShouldBe(0.3m);
        target.PerpWeights["BTC"].ShouldBe(-0.5m);
    }

    [Fact]
    public void Overlay_uses_the_resolver_first_then_the_catalogue_and_renames_cash()
    {
        var overlay = new ModelDefinition { Rule = ModelRules.Overlay, BaseModelCode = "core-balanced", CashAsset = "USDT" };

        TargetPortfolio fromCatalogue = Engine.Calculate(overlay, EngineTestData.Snapshot(), EngineTestData.Account());
        fromCatalogue.ShouldBeValid();
        fromCatalogue.Weight("BTC").ShouldBe(0.5m);
        fromCatalogue.Weight("USDT").ShouldBe(0.15m);
        fromCatalogue.SpotWeights.ShouldNotContainKey("USDC");
        fromCatalogue.Explanation["base_model"].ShouldBe("core-balanced");

        ModelDefinition custom = EngineTestData.StaticDefinition(("ETH", 1m));
        TargetPortfolio fromResolver = Engine.Calculate(overlay, EngineTestData.Snapshot(), EngineTestData.Account(), code => code == "core-balanced" ? custom : null);
        fromResolver.Weight("ETH").ShouldBe(1m);
    }

    [Fact]
    public void Overlay_with_an_unknown_base_fails_clearly()
    {
        var overlay = new ModelDefinition { Rule = ModelRules.Overlay, BaseModelCode = "nope" };

        Should.Throw<EngineDataException>(() => Engine.Calculate(overlay, EngineTestData.Snapshot(), EngineTestData.Account()));
    }

    [Fact]
    public void Calendar_due_makes_a_rebalance_due_even_inside_the_band()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.7m), ("ETH", 0.3m));
        definition.Rebalance = new RebalancePolicy { Calendar = "monthly", Band = 0.03m };
        var inBand = new Dictionary<string, decimal> { ["BTC"] = 0.71m, ["ETH"] = 0.29m };

        Engine.Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account(spot: inBand, lastRebalance: new DateTime(2026, 10, 1)))
            .RebalanceDue.ShouldBeFalse();
        Engine.Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account(spot: inBand, lastRebalance: new DateTime(2026, 9, 1)))
            .RebalanceDue.ShouldBeTrue();
    }

    [Fact]
    public void Band_breach_makes_a_rebalance_due_between_calendar_dates()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.7m), ("ETH", 0.3m));
        definition.Rebalance = new RebalancePolicy { Calendar = "monthly", Band = 0.03m };
        var drifted = new Dictionary<string, decimal> { ["BTC"] = 0.74m, ["ETH"] = 0.26m };

        TargetPortfolio target = Engine.Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account(spot: drifted, lastRebalance: new DateTime(2026, 10, 1)));

        target.RebalanceDue.ShouldBeTrue();
        target.Explanation["calendar_due"].ShouldBe("no");
        target.Explanation["max_drift"].ShouldBe("4.00%");
    }

    [Fact]
    public void Threshold_rule_ignores_the_calendar()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.8m), ("ETH", 0.2m));
        definition.Rule = ModelRules.Threshold;
        definition.Rebalance = new RebalancePolicy { Calendar = "daily", Band = 0.05m };
        var inBand = new Dictionary<string, decimal> { ["BTC"] = 0.78m, ["ETH"] = 0.22m };

        TargetPortfolio target = Engine.Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account(spot: inBand, lastRebalance: new DateTime(2026, 1, 1)));

        target.RebalanceDue.ShouldBeFalse();
    }

    [Fact]
    public void Cash_like_balances_count_as_the_model_cash_when_measuring_drift()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.85m), ("USDC", 0.15m));
        definition.Rebalance = new RebalancePolicy { Calendar = "monthly", Band = 0.02m };
        var heldInUsdt = new Dictionary<string, decimal> { ["BTC"] = 0.85m, ["USDT"] = 0.15m };

        TargetPortfolio target = Engine.Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account(spot: heldInUsdt, lastRebalance: new DateTime(2026, 10, 2)));

        target.RebalanceDue.ShouldBeFalse();
    }

    [Fact]
    public void Perp_drift_counts_against_the_band()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.95m), ("USDC", 0.05m));
        definition.Perp = new PerpSleeve { Mode = PerpModes.Basis, Assets = ["BTC"] };
        var spot = new Dictionary<string, decimal> { ["BTC"] = 0.95m, ["USDC"] = 0.05m };

        TargetPortfolio target = Engine.Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account(spot: spot, lastRebalance: new DateTime(2026, 10, 2)));

        target.RebalanceDue.ShouldBeTrue();
    }

    [Fact]
    public void An_option_roll_makes_a_rebalance_due()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 1m));
        definition.Options = new OptionSleeve { Strategy = OptionStrategies.CoveredCall, Underlying = "BTC", CallMoneyness = 1.1m, TenorDays = 30 };
        var spot = new Dictionary<string, decimal> { ["BTC"] = 1m };
        var held = new OptionPositionState("BTC-29OCT26-110000-C", "BTC", OptionRight.Call, 110_000m, EngineTestData.AsOf.AddDays(1), -10m);
        var heldFar = held with { Expiry = EngineTestData.AsOf.AddDays(20) };

        TargetPortfolio rolling = Engine.Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account(spot: spot, options: [held], lastRebalance: new DateTime(2026, 10, 2)));
        TargetPortfolio holding = Engine.Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account(spot: spot, options: [heldFar], lastRebalance: new DateTime(2026, 10, 2)));

        rolling.RebalanceDue.ShouldBeTrue();
        rolling.Explanation.ShouldContainKey("option_change");
        holding.RebalanceDue.ShouldBeFalse();
    }

    [Fact]
    public void Engine_is_deterministic()
    {
        CatalogueModel model = new ModelCatalogue().Find("min-variance-majors")!;
        MarketSnapshot market = EngineTestData.Snapshot();

        TargetPortfolio first = Engine.Calculate(model.Definition, market, EngineTestData.Account());
        TargetPortfolio second = Engine.Calculate(model.Definition, market, EngineTestData.Account());

        second.SpotWeights.ShouldBe(first.SpotWeights);
        second.Explanation.ShouldBe(first.Explanation);
    }

    [Fact]
    public void Threshold_rule_trades_on_its_band_parameter_not_only_the_rebalance_band()
    {
        ModelDefinition definition = EngineTestData.StaticDefinition(("BTC", 0.8m), ("ETH", 0.2m));
        definition.Rule = ModelRules.Threshold;
        definition.Parameters["band"] = 0.10m;
        definition.Rebalance = new RebalancePolicy { Calendar = "daily", Band = 0.02m };
        var drifted = new Dictionary<string, decimal> { ["BTC"] = 0.75m, ["ETH"] = 0.25m }; // 5 pp: inside the 10 % threshold

        TargetPortfolio target = Engine.Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account(spot: drifted, lastRebalance: new DateTime(2026, 1, 1)));

        target.RebalanceDue.ShouldBeFalse();
        target.Explanation["band"].ShouldBe(target.Explanation["threshold_band"]);
    }
}
