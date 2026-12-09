// Copied from Katalepsis Horizen.Ria.Tests/Execution/TargetPolicyTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

public class TargetPolicyTests
{
    private static readonly RiaPolicy Open = new() { MaxWeightPerAsset = 1m, DerivativesAllowed = true, OptionsAllowed = true };

    private static TargetPortfolio Raw() =>
        new()
        {
            SpotWeights = new() { ["BTC"] = 0.5m, ["ETH"] = 0.25m, ["SOL"] = 0.10m, ["USDC"] = 0.15m },
            PerpWeights = new() { ["BTC"] = -0.3m },
            OptionLegs = [new OptionLegTarget("ETH", OptionRight.Call, 3_000m, new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc), -1m, null, "covered_call")],
        };

    private static PolicyOutcome Apply(
        TargetPortfolio raw,
        RiaPolicy? policy = null,
        RiaAccountRestrictions? restrictions = null,
        bool derivatives = true,
        bool options = true,
        ProposalKind kind = ProposalKind.Rebalance
    ) => TargetPolicy.Apply(raw, "USDC", "USDT", policy ?? Open, restrictions ?? new RiaAccountRestrictions(), derivatives, options, kind);

    [Fact]
    public void Model_cash_is_mapped_to_the_account_cash_asset()
    {
        PolicyOutcome outcome = Apply(Raw());

        outcome.Target.SpotWeights.ShouldNotContainKey("USDC");
        outcome.Target.SpotWeights["USDT"].ShouldBe(0.15m);
        outcome.Target.SpotWeights.Values.Sum().ShouldBe(1m);
    }

    [Fact]
    public void Restricted_and_excluded_assets_go_to_cash_including_their_derivatives()
    {
        PolicyOutcome outcome = Apply(
            Raw(),
            policy: new RiaPolicy { MaxWeightPerAsset = 1m, DerivativesAllowed = true, OptionsAllowed = true, RestrictedAssets = ["sol"] },
            restrictions: new RiaAccountRestrictions { ExcludedAssets = ["ETH", "BTC"] }
        );

        outcome.Target.SpotWeights.Keys.ShouldBe(["USDT"], ignoreOrder: true);
        outcome.Target.SpotWeights["USDT"].ShouldBe(1m);
        outcome.Target.PerpWeights.ShouldBeEmpty();
        outcome.Target.OptionLegs.ShouldBeEmpty();
        outcome.RestrictedAssets.ShouldContain("SOL");
        outcome.RestrictedAssets.ShouldContain("BTC-PERP");
        outcome.RestrictedSet.ShouldContain("ETH");
    }

    [Fact]
    public void Per_asset_caps_move_the_excess_to_cash()
    {
        PolicyOutcome outcome = Apply(
            Raw(),
            policy: new RiaPolicy { MaxWeightPerAsset = 0.4m, DerivativesAllowed = true, OptionsAllowed = true },
            restrictions: new RiaAccountRestrictions { MaxWeights = new() { ["sol"] = 0.05m } }
        );

        outcome.Target.SpotWeights["BTC"].ShouldBe(0.4m);
        outcome.Target.SpotWeights["SOL"].ShouldBe(0.05m);
        outcome.Target.SpotWeights["USDT"].ShouldBe(0.15m + 0.1m + 0.05m);
        outcome.CappedAssets.ShouldBe(["BTC", "SOL"], ignoreOrder: true);
    }

    [Fact]
    public void A_capped_spot_weight_scales_its_perp_hedge_by_the_same_factor()
    {
        var basis = new TargetPortfolio
        {
            SpotWeights = new() { ["BTC"] = 0.95m, ["USDC"] = 0.05m },
            PerpWeights = new() { ["BTC"] = -0.95m },
        };

        PolicyOutcome outcome = Apply(basis, policy: new RiaPolicy { MaxWeightPerAsset = 0.85m, DerivativesAllowed = true, OptionsAllowed = true });

        outcome.Target.SpotWeights["BTC"].ShouldBe(0.85m);
        outcome.Target.PerpWeights["BTC"].ShouldBe(-0.85m);
        (outcome.Target.SpotWeights["BTC"] + outcome.Target.PerpWeights["BTC"]).ShouldBe(0m);
    }

    [Fact]
    public void An_uncapped_asset_keeps_its_perp_weight()
    {
        PolicyOutcome outcome = Apply(Raw(), policy: new RiaPolicy { MaxWeightPerAsset = 0.6m, DerivativesAllowed = true, OptionsAllowed = true });

        outcome.Target.SpotWeights["BTC"].ShouldBe(0.5m);
        outcome.Target.PerpWeights["BTC"].ShouldBe(-0.3m);
    }

    [Fact]
    public void Perps_are_stripped_unless_both_account_and_firm_allow_derivatives()
    {
        PolicyOutcome accountDenied = Apply(Raw(), derivatives: false);
        accountDenied.Target.PerpWeights.ShouldBeEmpty();
        accountDenied.PerpsStripped.ShouldBeTrue();
        Apply(Raw(), policy: new RiaPolicy { MaxWeightPerAsset = 1m, OptionsAllowed = true }).PerpsStripped.ShouldBeTrue();
        Apply(Raw()).Target.PerpWeights["BTC"].ShouldBe(-0.3m);
    }

    [Fact]
    public void Options_are_stripped_unless_allowed()
    {
        PolicyOutcome outcome = Apply(Raw(), options: false);

        outcome.Target.OptionLegs.ShouldBeEmpty();
        outcome.OptionsStripped.ShouldBeTrue();
        outcome.Target.SpotWeights["ETH"].ShouldBe(0.25m);
    }

    [Fact]
    public void Liquidation_targets_all_cash()
    {
        PolicyOutcome outcome = Apply(Raw(), kind: ProposalKind.Liquidation);

        outcome.Target.SpotWeights.ShouldBe(new Dictionary<string, decimal> { ["USDT"] = 1m });
        outcome.Target.PerpWeights.ShouldBeEmpty();
        outcome.Target.OptionLegs.ShouldBeEmpty();
    }
}
