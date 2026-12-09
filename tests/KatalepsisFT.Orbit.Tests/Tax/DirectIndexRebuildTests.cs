// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.DirectIndexing;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Integration.MarketData;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.Engine;
using KatalepsisFT.Orbit.Tests.Engine.MarketData;
using KatalepsisFT.Orbit.Tests.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

/// <summary>
/// An index keeps the constituents an account holds until its calendar says to rebuild. A client whose rules changed since
/// the account last traded cannot wait for that, and the index "as published" must not be built from what the account holds.
/// </summary>
public class DirectIndexRebuildTests : IDisposable
{
    private static readonly DateTime Rebalanced = EngineTestData.AsOf; // the market's date: the monthly calendar is not due

    private readonly ExecutionFixture _fixture = new();

    public DirectIndexRebuildTests()
    {
        _fixture.Market = EngineTestData.Snapshot();
    }

    public void Dispose() => _fixture.Dispose();

    private static ModelDefinition Index() =>
        new()
        {
            Rule = ModelRules.Index,
            CashAsset = "USDC",
            Index = new IndexRules { Count = 5, Weighting = "cap", CapWeight = 0.5m, MinAverageDailyVolumeUsd = 0m, BufferRanks = 0, Reconstitution = "monthly" },
            Rebalance = new RebalancePolicy { Band = 0.02m, MinTradeUsd = 10m },
        };

    /// <summary>An index account that holds <paramref name="held"/> and completed a rebalance on the market's date.</summary>
    private int SeedRebalanced(Dictionary<string, decimal> held, RiaAccountRestrictions? restrictions = null)
    {
        int id = _fixture.SeedAccount(Index(), restrictions: restrictions, cashAsset: "USDC", spot: held);
        using RiaDbContext db = _fixture.NewDb();
        db.Proposals.Add(
            new RiaProposal
            {
                AccountId = id,
                ModelVersionId = db.Subscriptions.Single(s => s.AccountId == id).ModelVersionId,
                Kind = ProposalKind.Rebalance,
                Status = ProposalStatus.Completed,
                CreatedAt = DateTime.UtcNow,
                CompletedAt = Rebalanced,
            }
        );
        db.SaveChanges();
        return id;
    }

    private static Dictionary<string, decimal> FiveHeld() =>
        new() { ["BTC"] = 0.3m, ["ETH"] = 3m, ["XRP"] = 4_000m, ["SOL"] = 50m, ["BNB"] = 20m, ["USDC"] = 100m };

    private static Dictionary<string, decimal> WithoutXrpHeld() =>
        new() { ["BTC"] = 0.3m, ["ETH"] = 3m, ["SOL"] = 50m, ["BNB"] = 20m, ["ADA"] = 12_000m, ["USDC"] = 100m };

    private void SetRestrictions(int accountId, RiaAccountRestrictions restrictions)
    {
        using RiaDbContext db = _fixture.NewDb();
        db.Accounts.Single(a => a.Id == accountId).RestrictionsJson = RiaJson.Serialize(restrictions);
        db.SaveChanges();
    }

    private async Task<AccountEvaluation> EvaluateAsync(int accountId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        RiaAccount account = await db.Accounts.Include(a => a.Wallets).Include(a => a.Firm).SingleAsync(a => a.Id == accountId);
        AccountModelContext model = (await new AccountData(db).LoadModelAsync(account, default))!;
        return await new AccountEvaluator(db, new AccountData(db), _fixture.PaperFactory(db), _fixture.Loader(), TargetEngine.CreateDefault()).EvaluateAsync(account, model, ProposalKind.Rebalance, default);
    }

    [Fact]
    public async Task An_account_that_rebalanced_today_and_then_excludes_an_asset_gets_a_target_without_it_and_with_a_replacement()
    {
        int id = SeedRebalanced(FiveHeld());
        Dictionary<string, decimal> before = (await EvaluateAsync(id)).Policy.Target.SpotWeights;
        before.Keys.Where(a => a != "USDC").OrderBy(a => a).ShouldBe(["BNB", "BTC", "ETH", "SOL", "XRP"]); // the calendar is not due: the held five

        SetRestrictions(id, new RiaAccountRestrictions { ExcludedAssets = ["XRP"], ChangedAt = Rebalanced.AddDays(1) });
        Dictionary<string, decimal> after = (await EvaluateAsync(id)).Policy.Target.SpotWeights;

        after.ShouldNotContainKey("XRP");
        after.Keys.Where(a => a != "USDC").Count().ShouldBe(5);
        after.Keys.Except(["USDC", "BNB", "BTC", "ETH", "SOL"]).ShouldNotBeEmpty("a replacement constituent took XRP's place");
        after.GetValueOrDefault("USDC").ShouldBe(0m, 1e-6m);
        after.Values.Sum().ShouldBe(1m, 1e-6m);
    }

    [Fact]
    public async Task Rules_that_changed_before_the_last_trade_do_not_force_a_rebuild()
    {
        // The account traded after the rules changed, so it is already on its own index and the calendar governs again.
        int id = SeedRebalanced(WithoutXrpHeld(), new RiaAccountRestrictions { ExcludedAssets = ["XRP"], ChangedAt = Rebalanced.AddDays(-1) });

        Dictionary<string, decimal> target = (await EvaluateAsync(id)).Policy.Target.SpotWeights;

        target.Keys.Where(a => a != "USDC").OrderBy(a => a).ShouldBe(["ADA", "BNB", "BTC", "ETH", "SOL"]);
    }

    [Fact]
    public async Task A_held_exclusion_without_a_change_stamp_keeps_the_held_constituents_until_the_calendar()
    {
        // The premise of the fix: without ChangedAt the index is not rebuilt and the excluded asset's place stays empty.
        int id = SeedRebalanced(FiveHeld(), new RiaAccountRestrictions { ExcludedAssets = ["XRP"] });

        Dictionary<string, decimal> target = (await EvaluateAsync(id)).Policy.Target.SpotWeights;

        target.ShouldNotContainKey("XRP");
        target.Keys.Where(a => a != "USDC").Count().ShouldBe(4);
    }

    // ------------------------------------------------------------ the comparison

    private DirectIndexService Service(RiaDbContext db, IAccountValuationService? valuation = null)
    {
        var handler = new FakeHttpMessageHandler(); // no prices: the tracking error is left out
        var binance = new BinancePublicClient(handler.Factory(), new MemoryCache(new MemoryCacheOptions()), new FixedTimeProvider(new DateTimeOffset(Rebalanced, TimeSpan.Zero)));
        return new DirectIndexService(db, new AccountData(db), new AccountEvaluator(db, new AccountData(db), _fixture.PaperFactory(db), _fixture.Loader(), TargetEngine.CreateDefault()), binance, valuation ?? Substitute.For<IAccountValuationService>());
    }

    [Fact]
    public async Task The_index_as_published_contains_an_asset_the_account_no_longer_holds()
    {
        // After a rebalance the account holds its own version of the index; the published side must still be the whole index.
        int id = SeedRebalanced(WithoutXrpHeld(), new RiaAccountRestrictions { ExcludedAssets = ["XRP"], ChangedAt = Rebalanced.AddDays(-1) });
        await using RiaDbContext db = _fixture.NewDb();

        DirectIndexDto dto = (await Service(db).GetAsync(id, null, default))!;

        dto.Applies.ShouldBeTrue();
        DirectIndexLine xrp = dto.Lines.Single(l => l.Asset == "XRP");
        xrp.IndexWeight.ShouldBeGreaterThan(0m);
        xrp.HeldWeight.ShouldBe(0m);
        xrp.ClientWeight.ShouldBe(0m);
        xrp.Excluded.ShouldBeTrue();
        dto.Lines.Where(l => l.IndexWeight > 0m && l.Asset != "USDC").Count().ShouldBe(5);
        dto.Lines.Where(l => l.ClientWeight > 0m && l.Asset != "USDC").Count().ShouldBe(5);
        dto.ActiveShare.ShouldBeGreaterThan(0m);
    }

    [Fact]
    public async Task A_what_if_rebuilds_the_clients_side_now_and_stores_nothing()
    {
        int id = SeedRebalanced(FiveHeld());
        await using RiaDbContext db = _fixture.NewDb();

        DirectIndexDto dto = (await Service(db).GetAsync(id, new DirectIndexInput(["SOL"], null), default))!;

        dto.Saved.ShouldBeFalse();
        dto.Lines.Single(l => l.Asset == "SOL").ClientWeight.ShouldBe(0m);
        dto.Lines.Count(l => l.ClientWeight > 0m && l.Asset != "USDC").ShouldBe(5);
        await using RiaDbContext check = _fixture.NewDb();
        RiaJson.Deserialize<RiaAccountRestrictions>((await check.Accounts.SingleAsync(a => a.Id == id)).RestrictionsJson).ExcludedAssets.ShouldBeEmpty();
    }

    [Fact]
    public async Task Saving_rules_stamps_the_change_time_audits_it_and_values_the_account()
    {
        int id = SeedRebalanced(FiveHeld());
        IAccountValuationService valuation = Substitute.For<IAccountValuationService>();
        DateTime before = DateTime.UtcNow;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            (await Service(db, valuation).SaveAsync(id, new DirectIndexInput([" xrp "], new Dictionary<string, decimal> { ["btc"] = 0.3m }), 4, default)).ShouldBe(DirectIndexSaveResult.Done);
        }

        await using RiaDbContext check = _fixture.NewDb();
        RiaAccountRestrictions rules = RiaJson.Deserialize<RiaAccountRestrictions>((await check.Accounts.SingleAsync(a => a.Id == id)).RestrictionsJson);
        rules.ExcludedAssets.ShouldBe(["XRP"]);
        rules.MaxWeights.ShouldBe(new Dictionary<string, decimal> { ["BTC"] = 0.3m });
        rules.ChangedAt.ShouldNotBeNull().ShouldBeInRange(before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
        (await check.AuditEvents.CountAsync(e => e.Type == "DirectIndexRulesChanged" && e.SubjectId == id)).ShouldBe(1);
        await valuation.Received(1).ValueAccountAsync(id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Validate_refuses_more_than_forty_exclusions_or_forty_largest_weights()
    {
        List<string> forty = Enumerable.Range(0, 40).Select(i => "A" + i).ToList();

        DirectIndexService.Validate(new DirectIndexInput(forty, null)).ShouldBeNull();
        DirectIndexService.Validate(new DirectIndexInput([.. forty, "B"], null)).ShouldNotBeNull().ShouldContain("40");
        DirectIndexService.Validate(new DirectIndexInput(null, forty.ToDictionary(a => a, _ => 0.5m))).ShouldBeNull();
        DirectIndexService.Validate(new DirectIndexInput(null, forty.Append("B").ToDictionary(a => a, _ => 0.5m))).ShouldNotBeNull().ShouldContain("40");
    }

    [Theory]
    [InlineData("")]
    [InlineData("BT C")]
    [InlineData("ABCDEFGHIJKLMNOP")] // 16 characters
    public void Validate_refuses_tickers_that_are_not_letters_and_digits_up_to_fifteen(string ticker)
    {
        DirectIndexService.Validate(new DirectIndexInput([ticker], null)).ShouldNotBeNull();
        DirectIndexService.Validate(new DirectIndexInput(null, new Dictionary<string, decimal> { [ticker] = 0.1m })).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-0.1)]
    [InlineData(1.01)]
    public void Validate_refuses_a_largest_weight_outside_zero_to_one(double weight)
    {
        DirectIndexService.Validate(new DirectIndexInput(null, new Dictionary<string, decimal> { ["BTC"] = (decimal)weight })).ShouldNotBeNull();
    }
}
