// Copied from Katalepsis Horizen.Ria.Tests/Engine/ModelCatalogueTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Engine.Sleeves;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Engine;

public class ModelCatalogueTests
{
    private static readonly string[] Codes =
    [
        "core-balanced", "core-conservative", "bitcoin-first", "btc-eth-70-30", "vol-targeted-core", "crypto-trend",
        "trend-filtered-bitcoin", "risk-parity-majors", "min-variance-majors", "top10-cap", "top20-equal", "top10-sqrt",
        "smart-contract-platforms", "defi-blue-chips", "ex-btc-large-caps", "btc-basis-yield", "eth-basis-yield", "hedged-core",
        "top10-funding-overlay", "drawdown-protected-bitcoin", "btc-covered-call", "eth-covered-call", "bitcoin-collar",
        "buffered-bitcoin", "cash-secured-put-btc", "core-tail-hedge",
    ];

    private readonly ModelCatalogue _catalogue = new();

    [Fact]
    public void Ships_exactly_the_26_models_of_the_design()
    {
        IReadOnlyList<CatalogueModel> models = _catalogue.GetModels();

        models.Select(m => m.Code).ShouldBe(Codes);
        models.Select(m => m.Code).Distinct().Count().ShouldBe(26);
        models.ShouldAllBe(m => m.Name.Length > 0 && m.Description.Length > 20 && m.Venues.Count > 0);
    }

    [Theory]
    [InlineData("core-balanced", ModelKind.Static, false, false)]
    [InlineData("bitcoin-first", ModelKind.Threshold, false, false)]
    [InlineData("crypto-trend", ModelKind.RuleBased, false, false)]
    [InlineData("top20-equal", ModelKind.Index, false, false)]
    [InlineData("hedged-core", ModelKind.SpotPerp, true, false)]
    [InlineData("buffered-bitcoin", ModelKind.Options, false, true)]
    [InlineData("core-tail-hedge", ModelKind.Options, false, true)]
    public void Kinds_and_requirements(string code, ModelKind kind, bool derivatives, bool options)
    {
        CatalogueModel model = _catalogue.Find(code)!;

        model.Kind.ShouldBe(kind);
        model.RequiresDerivatives.ShouldBe(derivatives);
        model.RequiresOptions.ShouldBe(options);
        if (options)
        {
            model.Venues.ShouldBe(["DeribitTestnet"]);
        }
        else if (derivatives)
        {
            model.Venues.ShouldNotContain("CoinbasePrime");
            model.Venues.ShouldContain("Kucoin");
        }
        else
        {
            model.Venues.ShouldContain("CoinbasePrime");
        }
    }

    [Fact]
    public void Definitions_match_the_design_table()
    {
        ModelDefinition core = _catalogue.Find("core-balanced")!.Definition;
        core.Weights.ShouldBe(new Dictionary<string, decimal> { ["BTC"] = 0.50m, ["ETH"] = 0.25m, ["SOL"] = 0.10m, ["USDC"] = 0.15m }, ignoreOrder: true);
        core.Rebalance.Band.ShouldBe(0.02m);
        core.Rebalance.Calendar.ShouldBe("monthly");

        ModelDefinition top10 = _catalogue.Find("top10-cap")!.Definition;
        top10.Index!.Count.ShouldBe(10);
        top10.Index.CapWeight.ShouldBe(0.25m);
        top10.Index.BufferRanks.ShouldBe(3);

        ModelDefinition drawdown = _catalogue.Find("drawdown-protected-bitcoin")!.Definition;
        drawdown.Perp!.Mode.ShouldBe(PerpModes.DrawdownHedge);
        drawdown.Perp.HedgeRatio.ShouldBe(0.75m);
        drawdown.Perp.Parameters["drawdownTrigger"].ShouldBe(0.15m);

        ModelDefinition tail = _catalogue.Find("core-tail-hedge")!.Definition;
        tail.BaseModelCode.ShouldBe("core-balanced");
        tail.Options!.BudgetPerYear.ShouldBe(0.01m);
        tail.Options.PutMoneyness.ShouldBe(0.75m);
        tail.Options.TenorDays.ShouldBe(90);
    }

    [Fact]
    public void Every_model_runs_through_the_engine_on_a_full_synthetic_snapshot()
    {
        var engine = TargetEngine.CreateDefault(_catalogue);
        MarketSnapshot market = EngineTestData.Snapshot(
            funding: new Dictionary<string, decimal> { ["BTC"] = 0.20m, ["ETH"] = 0.05m, ["SOL"] = 0.30m },
            chain: EngineTestData.Chain("BTC", 100_000m, 1_000m, 0.55, EngineTestData.AsOf, 7, 30, 90)
        );

        foreach (CatalogueModel model in _catalogue.GetModels())
        {
            TargetPortfolio target = engine.Calculate(model.Definition, market, EngineTestData.Account(), _catalogue.ResolveDefinition);

            target.ShouldBeValid();
            target.RebalanceDue.ShouldBeTrue();
            target.Explanation.ShouldNotBeEmpty();
            OptionCover.Violations(target, 1_000_000m, market, model.Definition.CashAsset).ShouldBeEmpty(model.Code);
            if (model.RequiresOptions)
            {
                target.OptionLegs.ShouldNotBeEmpty(model.Code);
            }
        }
    }

    [Fact]
    public void Sleeve_models_produce_their_hedges()
    {
        var engine = TargetEngine.CreateDefault(_catalogue);
        MarketSnapshot market = EngineTestData.Snapshot(funding: new Dictionary<string, decimal> { ["BTC"] = 0.20m, ["ETH"] = 0.30m });

        TargetPortfolio basis = engine.Calculate(_catalogue.Find("btc-basis-yield")!.Definition, market, EngineTestData.Account());
        basis.PerpWeights["BTC"].ShouldBe(-0.95m);

        TargetPortfolio funding = engine.Calculate(_catalogue.Find("top10-funding-overlay")!.Definition, market, EngineTestData.Account());
        funding.PerpWeights["BTC"].ShouldBe(-funding.Weight("BTC") * 0.5m);
        funding.PerpWeights["ETH"].ShouldBe(-funding.Weight("ETH") * 0.5m);
        funding.PerpWeights.Count.ShouldBe(2);
    }

    [Fact]
    public void Definitions_round_trip_through_the_module_json()
    {
        foreach (CatalogueModel model in _catalogue.GetModels())
        {
            string json = RiaJson.Serialize(model.Definition);
            ModelDefinition copy = RiaJson.Deserialize<ModelDefinition>(json);

            RiaJson.Serialize(copy).ShouldBe(json);
        }
    }

    [Fact]
    public void Requirements_list_only_what_each_model_needs()
    {
        DefinitionRequirements core = DefinitionRequirements.For(_catalogue.Find("core-balanced")!.Definition, _catalogue.ResolveDefinition);
        core.SpotAssets.ShouldBe(["BTC", "ETH", "SOL"]);
        core.NeedsMarketCaps.ShouldBeFalse();
        core.OptionUnderlyings.ShouldBeEmpty();

        DefinitionRequirements trend = DefinitionRequirements.For(_catalogue.Find("trend-filtered-bitcoin")!.Definition, _catalogue.ResolveDefinition);
        trend.HistoryDays.ShouldBeGreaterThanOrEqualTo(101);

        DefinitionRequirements funding = DefinitionRequirements.For(_catalogue.Find("top10-funding-overlay")!.Definition, _catalogue.ResolveDefinition);
        funding.NeedsMarketCaps.ShouldBeTrue();
        funding.FundingForAllSpotAssets.ShouldBeTrue();

        DefinitionRequirements csp = DefinitionRequirements.For(_catalogue.Find("cash-secured-put-btc")!.Definition, _catalogue.ResolveDefinition);
        csp.SpotAssets.ShouldBe(["BTC"]);
        csp.OptionUnderlyings.ShouldBe(["BTC"]);

        DefinitionRequirements tail = DefinitionRequirements.For(_catalogue.Find("core-tail-hedge")!.Definition, _catalogue.ResolveDefinition);
        tail.SpotAssets.ShouldBe(["BTC", "ETH", "SOL"], ignoreOrder: true);
    }

    [Fact]
    public void Every_call_returns_fresh_definitions()
    {
        _catalogue.Find("core-balanced")!.Definition.Weights["BTC"] = 0.9m;

        _catalogue.Find("core-balanced")!.Definition.Weights["BTC"].ShouldBe(0.5m);
    }
}
