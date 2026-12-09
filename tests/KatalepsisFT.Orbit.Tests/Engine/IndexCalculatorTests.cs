// Copied from Katalepsis Horizen.Ria.Tests/Engine/IndexCalculatorTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Calculators;
using KatalepsisFT.Orbit.Engine.Common;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Engine;

public class IndexCalculatorTests
{
    private static readonly IndexCalculator Calculator = new();

    [Fact]
    public void Excludes_stablecoins_wrapped_and_meme_assets()
    {
        TargetPortfolio target = Calculate(new IndexRules { Count = 10, CapWeight = 0.25m });

        target.ShouldBeValid();
        string[] constituents = Constituents(target);
        constituents.Length.ShouldBe(10);
        constituents.ShouldNotContain("USDT");
        constituents.ShouldNotContain("DOGE");
        constituents.ShouldNotContain("STETH");
        constituents.ShouldNotContain("WBTC");
        constituents.ShouldBe(["BTC", "ETH", "XRP", "SOL", "BNB", "TRX", "ADA", "LINK", "AVAX", "SUI"], ignoreOrder: true);
    }

    [Fact]
    public void Cap_weighting_redistributes_excess_iteratively()
    {
        TargetPortfolio target = Calculate(new IndexRules { Count = 10, CapWeight = 0.25m });

        target.Weight("BTC").ShouldBe(0.25m);
        target.Weight("ETH").ShouldBe(0.25m);
        Constituents(target).ShouldAllBe(a => target.Weight(a) <= 0.25m);
        (target.Weight("XRP") / target.Weight("SOL")).ShouldBe(150m / 95m, 1e-6m);
        target.Weight("USDC").ShouldBe(0m, 1e-8m);
    }

    [Fact]
    public void Sqrt_cap_is_less_concentrated_than_cap_weighting()
    {
        TargetPortfolio cap = Calculate(new IndexRules { Count = 10, CapWeight = 1m });
        TargetPortfolio sqrt = Calculate(new IndexRules { Count = 10, CapWeight = 1m, Weighting = "sqrt_cap" });

        sqrt.Weight("BTC").ShouldBeLessThan(cap.Weight("BTC"));
        (sqrt.Weight("BTC") / sqrt.Weight("ETH")).ShouldBe((decimal)Math.Sqrt(2_000d / 480d), 1e-6m);
        sqrt.ShouldBeValid();
    }

    [Fact]
    public void Equal_weighting_and_cash_weight()
    {
        TargetPortfolio target = Calculate(new IndexRules { Count = 20, Weighting = "equal", CashWeight = 0.1m });

        target.ShouldBeValid();
        Constituents(target).Length.ShouldBe(20);
        Constituents(target).ShouldAllBe(a => target.Weight(a) == 0.045m);
        target.Weight("USDC").ShouldBe(0.1m, 1e-8m);
    }

    [Fact]
    public void Include_and_exclude_lists_and_adv_floor()
    {
        TargetPortfolio themed = Calculate(
            new IndexRules { Count = 6, CapWeight = 0.35m, Include = ["ETH", "SOL", "AVAX", "SUI", "APT", "ADA", "NEAR", "DOT"] }
        );
        Constituents(themed).ShouldBe(["ETH", "SOL", "ADA", "AVAX", "SUI", "DOT"], ignoreOrder: true);
        themed.Weight("ETH").ShouldBe(0.35m);

        TargetPortfolio exBtc = Calculate(new IndexRules { Count = 10, Exclude = ["BTC"] });
        Constituents(exBtc).ShouldNotContain("BTC");

        var caps = EngineTestData.Caps().Select(c => c.Symbol == "XRP" ? c with { AverageDailyVolumeUsd = 1_000_000m } : c).ToList();
        TargetPortfolio liquid = Calculator.Calculate(
            Definition(new IndexRules { Count = 10 }),
            EngineTestData.Snapshot(caps: caps),
            EngineTestData.Account()
        );
        Constituents(liquid).ShouldNotContain("XRP");
    }

    [Fact]
    public void Buffer_keeps_a_current_constituent_until_count_plus_buffer()
    {
        var rules = new IndexRules { Count = 10, BufferRanks = 3 };
        // Eligible ranks: TON 11, XLM 12 (kept, inside 13); BCH is 14 and drops out.
        string[] current = ["BTC", "ETH", "XRP", "SOL", "BNB", "TRX", "ADA", "LINK", "TON", "XLM"];
        AccountState account = EngineTestData.Account(constituents: current, lastRebalance: new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc));

        TargetPortfolio target = Calculator.Calculate(Definition(rules), EngineTestData.Snapshot(), account);

        Constituents(target).ShouldBe(current, ignoreOrder: true);

        string[] withBch = ["BTC", "ETH", "XRP", "SOL", "BNB", "TRX", "ADA", "LINK", "TON", "BCH"];
        TargetPortfolio dropped = Calculator.Calculate(
            Definition(rules),
            EngineTestData.Snapshot(),
            EngineTestData.Account(constituents: withBch, lastRebalance: new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc))
        );
        Constituents(dropped).ShouldNotContain("BCH");
        Constituents(dropped).ShouldContain("AVAX");
    }

    [Fact]
    public void Strong_newcomer_displaces_the_worst_buffered_holder()
    {
        var rules = new IndexRules { Count = 10, BufferRanks = 3 };
        // XRP (rank 3) is new; the current list holds TON (11) and XLM (12) in the buffer zone.
        string[] current = ["BTC", "ETH", "SOL", "BNB", "TRX", "ADA", "LINK", "AVAX", "TON", "XLM"];

        TargetPortfolio target = Calculator.Calculate(
            Definition(rules),
            EngineTestData.Snapshot(),
            EngineTestData.Account(constituents: current, lastRebalance: new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc))
        );

        Constituents(target).ShouldContain("XRP");
        Constituents(target).ShouldContain("TON");
        Constituents(target).ShouldNotContain("XLM");
        Constituents(target).Length.ShouldBe(10);
    }

    [Fact]
    public void Between_reconstitutions_only_reweights_current_constituents()
    {
        var rules = new IndexRules { Count = 10, Reconstitution = "quarterly" };
        string[] current = ["BTC", "ETH", "XRP", "SOL", "BNB", "TRX", "ADA", "LINK", "TON", "HBAR"];
        AccountState account = EngineTestData.Account(constituents: current, lastRebalance: new DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc));

        TargetPortfolio target = Calculator.Calculate(Definition(rules), EngineTestData.Snapshot(), account);

        Constituents(target).ShouldBe(current, ignoreOrder: true);
        target.Explanation["reconstitution"].ShouldContain("not due");
    }

    [Fact]
    public void Missing_market_caps_fail_clearly()
    {
        MarketSnapshot market = EngineTestData.Snapshot(caps: []);

        Should.Throw<EngineDataException>(() => Calculator.Calculate(Definition(new IndexRules()), market, EngineTestData.Account()));
    }

    [Fact]
    public void Eligibility_ranks_by_market_cap()
    {
        List<AssetMarketCap> eligible = IndexUniverse.Eligible(new IndexRules(), EngineTestData.Caps(), "USDC");

        eligible.Select(c => c.Symbol).Take(5).ShouldBe(["BTC", "ETH", "XRP", "SOL", "BNB"]);
    }

    private static TargetPortfolio Calculate(IndexRules rules) =>
        Calculator.Calculate(Definition(rules), EngineTestData.Snapshot(), EngineTestData.Account());

    private static ModelDefinition Definition(IndexRules rules) => new() { Rule = ModelRules.Index, Index = rules };

    private static string[] Constituents(TargetPortfolio target) =>
        target.SpotWeights.Where(kv => !CashAssets.IsCash(kv.Key, "USDC") && kv.Value > 0m).Select(kv => kv.Key).ToArray();
}
