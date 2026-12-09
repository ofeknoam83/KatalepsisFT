// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.Engine;
using KatalepsisFT.Orbit.Tests.Execution;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

/// <summary>An account's own version of an index model: loaded by AccountData, targeted by the real engine, capped by the evaluator.</summary>
public class DirectIndexAccountTests : IDisposable
{
    private readonly ExecutionFixture _fixture = new();

    public DirectIndexAccountTests()
    {
        _fixture.Market = EngineTestData.Snapshot();
    }

    public void Dispose() => _fixture.Dispose();

    private static ModelDefinition Index(int count = 5, decimal cap = 0.5m, Action<IndexRules>? tweak = null)
    {
        var rules = new IndexRules { Count = count, Weighting = "cap", CapWeight = cap, MinAverageDailyVolumeUsd = 0m, BufferRanks = 0 };
        tweak?.Invoke(rules);
        return new ModelDefinition { Rule = ModelRules.Index, CashAsset = "USDC", Index = rules, Rebalance = new RebalancePolicy { Band = 0.02m, MinTradeUsd = 10m } };
    }

    private int Seed(ModelDefinition definition, RiaAccountRestrictions? restrictions = null, RiaPolicy? policy = null) =>
        _fixture.SeedAccount(definition, restrictions: restrictions, policy: policy, cashAsset: "USDC", spot: new Dictionary<string, decimal> { ["USDC"] = 100_000m });

    private async Task<(AccountModelContext Model, AccountEvaluation Evaluation)> EvaluateAsync(int accountId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        RiaAccount account = await db.Accounts.Include(a => a.Wallets).Include(a => a.Firm).SingleAsync(a => a.Id == accountId);
        AccountModelContext model = (await new AccountData(db).LoadModelAsync(account, default))!;
        var evaluator = new AccountEvaluator(db, new AccountData(db), _fixture.PaperFactory(db), _fixture.Loader(), TargetEngine.CreateDefault());
        return (model, await evaluator.EvaluateAsync(account, model, ProposalKind.Rebalance, default));
    }

    [Fact]
    public async Task An_index_account_with_an_excluded_asset_gets_its_own_index_without_it()
    {
        int plain = Seed(Index());
        int excluding = Seed(Index(), new RiaAccountRestrictions { ExcludedAssets = ["XRP"] });

        (AccountModelContext plainModel, AccountEvaluation plainEval) = await EvaluateAsync(plain);
        (AccountModelContext model, AccountEvaluation evaluation) = await EvaluateAsync(excluding);

        plainModel.Definition.ShouldBeSameAs(plainModel.Definition);
        plainModel.Definition.Index!.Exclude.ShouldBeEmpty();
        plainEval.Policy.Target.SpotWeights.ShouldContainKey("XRP"); // the premise: XRP is a constituent of this index
        model.Definition.Index!.Exclude.ShouldContain("XRP");
        model.ParentDefinition.Index!.Exclude.ShouldBeEmpty();
        Dictionary<string, decimal> spot = evaluation.Policy.Target.SpotWeights;
        spot.ShouldNotContainKey("XRP");
        spot.Count(c => c.Key != "USDC").ShouldBe(5); // the next asset in rank took its place
        evaluation.Policy.RestrictedAssets.ShouldBeEmpty(); // nothing was sent to cash for it
        spot.GetValueOrDefault("USDC").ShouldBe(0m, 1e-6m);
        spot.Values.Sum().ShouldBe(1m, 1e-6m);
    }

    [Fact]
    public async Task The_firms_restricted_assets_are_taken_out_of_the_index_too()
    {
        int accountId = Seed(Index(), policy: new RiaPolicy { RestrictedAssets = ["BNB"], MaxWeightPerAsset = 1m });

        (AccountModelContext model, AccountEvaluation evaluation) = await EvaluateAsync(accountId);

        model.Definition.Index!.Exclude.ShouldContain("BNB");
        evaluation.Policy.Target.SpotWeights.ShouldNotContainKey("BNB");
        evaluation.Policy.Target.SpotWeights.Values.Sum().ShouldBe(1m, 1e-6m);
    }

    [Fact]
    public async Task An_account_on_a_static_model_keeps_the_katalepsis_behaviour_the_excluded_weight_goes_to_cash()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            restrictions: new RiaAccountRestrictions { ExcludedAssets = ["BTC"] },
            cashAsset: "USDC",
            spot: new Dictionary<string, decimal> { ["USDC"] = 100_000m }
        );

        (AccountModelContext model, AccountEvaluation evaluation) = await EvaluateAsync(accountId);

        model.Definition.ShouldBeSameAs(model.ParentDefinition);
        model.Definition.Weights["BTC"].ShouldBe(0.5m);
        evaluation.Policy.Target.SpotWeights.ShouldNotContainKey("BTC");
        evaluation.Policy.Target.SpotWeights["USDC"].ShouldBe(0.7m, 1e-6m);
        evaluation.Policy.RestrictedAssets.ShouldBe(["BTC"]);
    }

    [Fact]
    public async Task An_index_without_exclusions_is_the_published_definition_itself()
    {
        int accountId = Seed(Index());

        (AccountModelContext model, _) = await EvaluateAsync(accountId);

        model.Definition.ShouldBeSameAs(model.ParentDefinition);
    }

    [Fact]
    public async Task A_cap_on_one_constituent_is_shared_among_the_others_and_not_sent_to_cash()
    {
        int accountId = Seed(Index(cap: 0.6m), new RiaAccountRestrictions { MaxWeights = new() { ["BTC"] = 0.2m } });
        int baseline = Seed(Index(cap: 0.6m));

        (_, AccountEvaluation capped) = await EvaluateAsync(accountId);
        (_, AccountEvaluation uncapped) = await EvaluateAsync(baseline);

        uncapped.Policy.Target.SpotWeights["BTC"].ShouldBeGreaterThan(0.2m);
        Dictionary<string, decimal> spot = capped.Policy.Target.SpotWeights;
        spot["BTC"].ShouldBe(0.2m, 1e-6m);
        spot.GetValueOrDefault("USDC").ShouldBe(0m, 1e-6m);
        spot.Values.Sum().ShouldBe(1m, 1e-6m);
        foreach (string asset in spot.Keys.Where(a => a is not ("BTC" or "USDC")))
        {
            spot[asset].ShouldBeGreaterThan(uncapped.Policy.Target.SpotWeights[asset]);
        }

        capped.Policy.CappedAssets.ShouldBeEmpty(); // the policy found nothing left to cut
    }

    [Fact]
    public async Task A_cap_on_a_static_model_still_sends_the_excess_to_cash()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            restrictions: new RiaAccountRestrictions { MaxWeights = new() { ["BTC"] = 0.2m } },
            cashAsset: "USDC",
            spot: new Dictionary<string, decimal> { ["USDC"] = 100_000m }
        );

        (_, AccountEvaluation evaluation) = await EvaluateAsync(accountId);

        evaluation.Policy.Target.SpotWeights["BTC"].ShouldBe(0.2m, 1e-6m);
        evaluation.Policy.Target.SpotWeights["USDC"].ShouldBe(0.5m, 1e-6m);
    }

    [Fact]
    public async Task Excluding_every_member_of_a_themed_index_holds_cash_and_never_opens_it_to_btc_or_eth()
    {
        int accountId = Seed(
            Index(count: 3, tweak: r => r.Include.AddRange(["UNI", "AAVE", "LINK"])),
            new RiaAccountRestrictions { ExcludedAssets = ["UNI", "AAVE", "LINK"] }
        );

        (AccountModelContext model, AccountEvaluation evaluation) = await EvaluateAsync(accountId);

        model.Definition.Index!.Include.ShouldBe(["UNI", "AAVE", "LINK"]);
        Dictionary<string, decimal> spot = evaluation.Policy.Target.SpotWeights;
        spot.Keys.Except(["USDC"]).ShouldBeEmpty();
        spot.GetValueOrDefault("USDC").ShouldBe(1m, 1e-6m);
    }
}
