// Copied from Katalepsis Horizen.Ria.Tests/Engine/PerpSleeveTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Sleeves;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Engine;

public class PerpSleeveTests
{
    [Fact]
    public void Basis_is_delta_neutral_and_keeps_cash_as_margin()
    {
        ModelDefinition definition = Definition(("BTC", 0.95m), ("USDC", 0.05m));
        definition.Perp = new PerpSleeve { Mode = PerpModes.Basis, Assets = ["BTC"], HedgeRatio = 1m };

        TargetPortfolio target = new PerpBasisCalculator().Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account());

        target.ShouldBeValid();
        target.PerpWeights["BTC"].ShouldBe(-0.95m);
        (target.Weight("BTC") + target.PerpWeights["BTC"]).ShouldBe(0m);
        target.Weight("USDC").ShouldBe(0.05m);
    }

    [Fact]
    public void Max_gross_per_asset_limits_the_hedge()
    {
        ModelDefinition definition = Definition(("BTC", 0.8m));
        definition.Perp = new PerpSleeve { Mode = PerpModes.Basis, Assets = ["BTC"], HedgeRatio = 1m, MaxGrossPerAsset = 0.5m };

        TargetPortfolio target = new PerpBasisCalculator().Calculate(definition, EngineTestData.Snapshot(), EngineTestData.Account());

        target.PerpWeights["BTC"].ShouldBe(-0.4m);
        target.Explanation.ShouldContainKey("btc_perp_limited");
    }

    [Fact]
    public void Trend_hedge_shorts_only_below_the_moving_average()
    {
        var closes = new Dictionary<string, List<decimal>>
        {
            ["BTC"] = EngineTestData.Line(120_000m, 100_000m, 60),
            ["ETH"] = EngineTestData.Line(3_000m, 4_000m, 60),
        };
        ModelDefinition definition = Definition(("BTC", 0.5m), ("ETH", 0.25m), ("SOL", 0.1m), ("USDC", 0.15m));
        definition.Perp = new PerpSleeve
        {
            Mode = PerpModes.TrendHedge,
            Assets = ["BTC", "ETH"],
            HedgeRatio = 0.75m,
            Parameters = new() { ["window"] = 30m },
        };

        TargetPortfolio target = new PerpTrendHedgeCalculator().Calculate(definition, EngineTestData.Snapshot(closes), EngineTestData.Account());

        target.PerpWeights["BTC"].ShouldBe(-0.375m);
        target.PerpWeights.ShouldNotContainKey("ETH");
        target.PerpWeights.ShouldNotContainKey("SOL");
        target.Explanation["btc_trend"].ShouldBe("down (hedged)");
    }

    [Theory]
    [InlineData(0.80, false, true)] // 20% below the high, not hedged → switch on
    [InlineData(0.90, false, false)] // 10% below, not hedged → stay off
    [InlineData(0.90, true, true)] // 10% below, hedged → keep (hysteresis)
    [InlineData(0.97, true, false)] // within 5% of the high → release
    public void Drawdown_hedge_has_hysteresis(double lastVsHigh, bool currentlyHedged, bool hedged)
    {
        List<decimal> closes = [.. EngineTestData.Line(90_000m, 100_000m, 50), .. EngineTestData.Line(99_000m, 100_000m * (decimal)lastVsHigh, 10)];
        ModelDefinition definition = Definition(("BTC", 1m));
        definition.Perp = new PerpSleeve
        {
            Mode = PerpModes.DrawdownHedge,
            Assets = ["BTC"],
            HedgeRatio = 0.75m,
            Parameters = new() { ["drawdownTrigger"] = 0.15m, ["drawdownRelease"] = 0.05m, ["lookback"] = 60m },
        };
        AccountState account = EngineTestData.Account(perp: currentlyHedged ? new Dictionary<string, decimal> { ["BTC"] = -0.75m } : null);

        TargetPortfolio target = new PerpDrawdownHedgeCalculator().Calculate(
            definition,
            EngineTestData.Snapshot(new Dictionary<string, List<decimal>> { ["BTC"] = closes }),
            account
        );

        target.PerpWeights.GetValueOrDefault("BTC").ShouldBe(hedged ? -0.75m : 0m);
    }

    [Fact]
    public void Funding_overlay_shorts_assets_with_high_funding_only()
    {
        ModelDefinition definition = Definition(("BTC", 0.4m), ("ETH", 0.3m), ("SOL", 0.3m));
        definition.Perp = new PerpSleeve
        {
            Mode = PerpModes.FundingOverlay,
            HedgeRatio = 0.5m,
            Parameters = new() { ["fundingThreshold"] = 0.15m },
        };
        var funding = new Dictionary<string, decimal> { ["BTC"] = 0.08m, ["ETH"] = 0.22m };

        TargetPortfolio target = new PerpFundingOverlayCalculator().Calculate(definition, EngineTestData.Snapshot(funding: funding), EngineTestData.Account());

        target.PerpWeights.ShouldBe(new Dictionary<string, decimal> { ["ETH"] = -0.15m });
        target.Explanation["sol_funding_7d_ann"].ShouldContain("n/a");
    }

    private static ModelDefinition Definition(params (string Asset, decimal Weight)[] weights) => EngineTestData.StaticDefinition(weights);
}
