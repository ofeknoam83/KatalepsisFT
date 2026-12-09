// Copied from Katalepsis Horizen.Ria.Tests/Engine/DefinitionRequirementsTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Engine;

/// <summary>History must cover the lookback a calculator uses by default when the definition sets no window.</summary>
public class DefinitionRequirementsTests
{
    [Theory]
    [InlineData(ModelRules.Static, 2)]
    [InlineData(ModelRules.VolTarget, 30)]
    [InlineData(ModelRules.TrendMa, 30)]
    [InlineData(ModelRules.RiskParity, 30)]
    [InlineData(ModelRules.MinVariance, 60)]
    [InlineData(ModelRules.DualMomentum, 90)]
    public void Rule_without_a_window_uses_the_calculator_default(string rule, int window)
    {
        var definition = new ModelDefinition { Rule = rule, Universe = ["BTC", "ETH"] };

        DefinitionRequirements.For(definition, null).HistoryDays.ShouldBeGreaterThanOrEqualTo(window + 1);
    }

    [Fact]
    public void Explicit_window_wins_over_the_default()
    {
        var definition = new ModelDefinition
        {
            Rule = ModelRules.VolTarget,
            Universe = ["BTC"],
            Parameters = new Dictionary<string, decimal> { ["window"] = 120m },
        };

        DefinitionRequirements.For(definition, null).HistoryDays.ShouldBeGreaterThanOrEqualTo(121);
    }

    [Theory]
    [InlineData("basis", 2)]
    [InlineData("trend_hedge", 30)]
    [InlineData("drawdown_hedge", 60)]
    public void Perp_sleeve_without_a_window_uses_the_calculator_default(string mode, int window)
    {
        var definition = new ModelDefinition
        {
            Rule = ModelRules.Static,
            Weights = new Dictionary<string, decimal> { ["BTC"] = 1m },
            Perp = new PerpSleeve { Mode = mode, Assets = ["BTC"] },
        };

        DefinitionRequirements.For(definition, null).HistoryDays.ShouldBeGreaterThanOrEqualTo(window + 1);
    }

    [Fact]
    public void Overlay_base_rule_default_is_covered()
    {
        var baseModel = new ModelDefinition { Rule = ModelRules.DualMomentum, Universe = ["BTC", "ETH"] };
        var overlay = new ModelDefinition { Rule = ModelRules.Overlay, BaseModelCode = "base" };

        DefinitionRequirements.For(overlay, code => code == "base" ? baseModel : null).HistoryDays.ShouldBeGreaterThanOrEqualTo(91);
    }
}
