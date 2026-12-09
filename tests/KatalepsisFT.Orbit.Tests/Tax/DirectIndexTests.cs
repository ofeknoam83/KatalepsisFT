// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.DirectIndexing;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Calculators;
using KatalepsisFT.Orbit.Tests.Engine;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

public class DirectIndexTests
{
    private static ModelDefinition Index(Action<IndexRules>? tweak = null)
    {
        var rules = new IndexRules { Count = 5, Weighting = "cap", CapWeight = 0.4m };
        tweak?.Invoke(rules);
        return new ModelDefinition { Rule = ModelRules.Index, Index = rules };
    }

    [Fact]
    public void Applies_only_to_an_index_rule_with_index_rules()
    {
        DirectIndex.Applies(Index()).ShouldBeTrue();
        DirectIndex.Applies(TestCatalogue.Static(("BTC", 1m))).ShouldBeFalse();
        DirectIndex.Applies(new ModelDefinition { Rule = ModelRules.Index, Index = null }).ShouldBeFalse();
    }

    [Fact]
    public void Personalise_adds_normalised_exclusions_and_leaves_the_parent_alone()
    {
        ModelDefinition parent = Index(r => r.Exclude.Add("DOGE"));

        ModelDefinition own = DirectIndex.Personalise(parent, [" shib ", "xrp", "SHIB", "doge", ""]);

        own.ShouldNotBeSameAs(parent);
        own.Index!.Exclude.ShouldBe(["DOGE", "SHIB", "XRP"]);
        parent.Index!.Exclude.ShouldBe(["DOGE"]);
        own.Index.Count.ShouldBe(5);
        own.Index.CapWeight.ShouldBe(0.4m);
    }

    [Fact]
    public void Personalise_leaves_the_include_whitelist_exactly_as_the_parents()
    {
        // Changed from the first version, which removed excluded assets from Include: an empty whitelist means "any asset",
        // so excluding every member of a themed index would have opened it to the whole market. Only Exclude grows.
        ModelDefinition parent = Index(r => r.Include.AddRange(["BTC", "ETH", "SOL"]));

        ModelDefinition own = DirectIndex.Personalise(parent, ["eth"]);

        own.Index!.Include.ShouldBe(["BTC", "ETH", "SOL"]);
        own.Index.Exclude.ShouldBe(["ETH"]);
        parent.Index!.Include.ShouldBe(["BTC", "ETH", "SOL"]);
        parent.Index.Exclude.ShouldBeEmpty();
    }

    [Fact]
    public void Excluding_every_member_of_a_themed_index_leaves_nothing_eligible_not_the_whole_market()
    {
        ModelDefinition parent = Index(r => r.Include.AddRange(["UNI", "AAVE", "LINK"]));
        ModelDefinition own = DirectIndex.Personalise(parent, ["UNI", "AAVE", "LINK"]);

        List<AssetMarketCap> eligible = IndexUniverse.Eligible(own.Index!, EngineTestData.Caps(), "USDC");

        eligible.ShouldBeEmpty();
        IndexUniverse.Eligible(parent.Index!, EngineTestData.Caps(), "USDC").Select(c => c.Symbol).OrderBy(x => x).ShouldBe(["AAVE", "LINK", "UNI"]);
    }

    [Fact]
    public void Personalise_returns_the_same_instance_when_nothing_changes()
    {
        ModelDefinition parent = Index(r => r.Exclude.Add("DOGE"));

        DirectIndex.Personalise(parent, []).ShouldBeSameAs(parent);
        DirectIndex.Personalise(parent, ["doge", " ", ""]).ShouldBeSameAs(parent);
    }

    [Fact]
    public void Personalise_returns_a_model_that_is_not_an_index_unchanged()
    {
        ModelDefinition model = TestCatalogue.Static(("BTC", 0.5m), ("USDC", 0.5m));

        DirectIndex.Personalise(model, ["BTC"]).ShouldBeSameAs(model);
        model.Weights.ShouldContainKey("BTC");
    }

    private static Dictionary<string, decimal> Spot(params (string Asset, decimal Weight)[] w) => w.ToDictionary(x => x.Asset, x => x.Weight, StringComparer.OrdinalIgnoreCase);

    private static decimal Sum(Dictionary<string, decimal> spot) => spot.Values.Sum();

    [Fact]
    public void ApplyCaps_leaves_weights_untouched_when_no_cap_binds()
    {
        Dictionary<string, decimal> spot = Spot(("BTC", 0.4m), ("ETH", 0.3m), ("SOL", 0.2m), ("USDC", 0.1m));

        DirectIndex.ApplyCaps(spot, new Dictionary<string, decimal> { ["BTC"] = 0.5m, ["XRP"] = 0.01m }, "USDC");

        spot["BTC"].ShouldBe(0.4m);
        spot["ETH"].ShouldBe(0.3m);
        spot["SOL"].ShouldBe(0.2m);
        spot["USDC"].ShouldBe(0.1m);
    }

    [Fact]
    public void ApplyCaps_ignores_caps_of_one_or_more_and_negative_caps()
    {
        Dictionary<string, decimal> spot = Spot(("BTC", 0.6m), ("ETH", 0.4m));

        DirectIndex.ApplyCaps(spot, new Dictionary<string, decimal> { ["BTC"] = 1m, ["ETH"] = -0.1m }, "USDC");

        spot["BTC"].ShouldBe(0.6m);
        spot["ETH"].ShouldBe(0.4m);
    }

    [Fact]
    public void ApplyCaps_shares_the_excess_among_the_others_in_proportion_to_their_weights()
    {
        Dictionary<string, decimal> spot = Spot(("BTC", 0.5m), ("ETH", 0.3m), ("SOL", 0.2m));

        DirectIndex.ApplyCaps(spot, new Dictionary<string, decimal> { ["BTC"] = 0.2m }, "USDC");

        spot["BTC"].ShouldBe(0.2m);
        spot["ETH"].ShouldBe(0.3m + 0.3m * 0.6m, 1e-9m); // 0.48
        spot["SOL"].ShouldBe(0.2m + 0.3m * 0.4m, 1e-9m); // 0.32
        Sum(spot).ShouldBe(1m, 1e-9m);
        spot.ContainsKey("USDC").ShouldBeFalse();
    }

    [Fact]
    public void ApplyCaps_respects_the_index_cap_for_those_that_receive()
    {
        Dictionary<string, decimal> spot = Spot(("BTC", 0.35m), ("ETH", 0.3m), ("SOL", 0.2m), ("XRP", 0.15m));

        DirectIndex.ApplyCaps(spot, new Dictionary<string, decimal> { ["BTC"] = 0.05m }, "USDC", indexCap: 0.35m);

        spot["BTC"].ShouldBe(0.05m);
        spot.Where(c => c.Key != "BTC").ShouldAllBe(c => c.Value <= 0.35m + 1e-9m);
        Sum(spot).ShouldBe(1m, 1e-9m);
        spot["ETH"].ShouldBeGreaterThan(0.3m);
    }

    [Fact]
    public void ApplyCaps_cascades_when_a_receiver_reaches_its_cap()
    {
        Dictionary<string, decimal> spot = Spot(("A", 0.5m), ("B", 0.3m), ("C", 0.2m));

        // A is cut to 0.1; its 0.4 goes 0.24 / 0.16 to B / C; B (0.54) breaks its 0.4 cap and passes 0.14 to C.
        DirectIndex.ApplyCaps(spot, new Dictionary<string, decimal> { ["A"] = 0.1m, ["B"] = 0.4m }, "USDC");

        spot["A"].ShouldBe(0.1m);
        spot["B"].ShouldBe(0.4m);
        spot["C"].ShouldBe(0.5m, 1e-9m);
        Sum(spot).ShouldBe(1m, 1e-9m);
        spot.ContainsKey("USDC").ShouldBeFalse();
    }

    [Fact]
    public void ApplyCaps_sends_what_cannot_be_placed_to_cash()
    {
        Dictionary<string, decimal> spot = Spot(("A", 0.6m), ("B", 0.4m));

        DirectIndex.ApplyCaps(spot, new Dictionary<string, decimal> { ["A"] = 0.1m, ["B"] = 0.2m }, "USDC");

        spot["A"].ShouldBe(0.1m);
        spot["B"].ShouldBe(0.2m);
        spot["USDC"].ShouldBe(0.7m, 1e-9m);
        Sum(spot).ShouldBe(1m, 1e-9m);
    }

    [Fact]
    public void ApplyCaps_sends_everything_cut_to_cash_when_every_constituent_is_capped_and_keeps_existing_cash()
    {
        Dictionary<string, decimal> spot = Spot(("A", 0.5m), ("USDC", 0.1m), ("B", 0.4m));

        DirectIndex.ApplyCaps(spot, new Dictionary<string, decimal> { ["A"] = 0.1m, ["B"] = 0.1m }, "usdc");

        spot["USDC"].ShouldBe(0.8m, 1e-9m);
        Sum(spot).ShouldBe(1m, 1e-9m);
    }

    [Fact]
    public void ApplyCaps_never_caps_the_cash_asset_and_does_not_hand_it_the_excess_as_a_taker()
    {
        Dictionary<string, decimal> spot = Spot(("BTC", 0.7m), ("ETH", 0.1m), ("USDC", 0.2m));

        DirectIndex.ApplyCaps(spot, new Dictionary<string, decimal> { ["BTC"] = 0.3m, ["USDC"] = 0.05m }, "USDC");

        spot["USDC"].ShouldBe(0.2m);
        spot["BTC"].ShouldBe(0.3m);
        spot["ETH"].ShouldBe(0.5m, 1e-9m);
    }

    [Fact]
    public void ApplyCaps_with_several_capped_assets_conserves_the_total()
    {
        Dictionary<string, decimal> spot = Spot(("A", 0.4m), ("B", 0.3m), ("C", 0.15m), ("D", 0.1m), ("E", 0.05m));
        decimal before = Sum(spot);

        DirectIndex.ApplyCaps(spot, new Dictionary<string, decimal> { ["A"] = 0.1m, ["B"] = 0.15m }, "USDC", indexCap: 0.4m);

        spot["A"].ShouldBe(0.1m);
        spot["B"].ShouldBe(0.15m);
        spot.Where(c => c.Key is not ("A" or "B")).ShouldAllBe(c => c.Value <= 0.4m + 1e-9m);
        Sum(spot).ShouldBe(before, 1e-9m);
    }
}
