// Copied from Katalepsis Horizen.Ria.Tests/Execution/ValuationServiceTests.cs at commit 9847e4f.
using System.Text.Json;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

/// <summary>RiaPositionSnapshot written by the valuation job: HoldingLine[] with target weights (design §6).</summary>
public sealed class ValuationServiceTests : IDisposable
{
    private readonly ExecutionFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private async Task<int> RunAsync()
    {
        await using RiaDbContext db = _fixture.NewDb();
        return await _fixture.Valuation(db).RunAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Snapshot_holds_holding_lines_with_target_weights_in_the_shared_json_format()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            spot: new Dictionary<string, decimal> { ["USDT"] = 5_000m, ["BTC"] = 0.1m }
        );

        (await RunAsync()).ShouldBe(1);

        await using RiaDbContext db = _fixture.NewDb();
        RiaPositionSnapshot snapshot = await db.PositionSnapshots.SingleAsync(s => s.AccountId == accountId);
        snapshot.NavUsd.ShouldBe(10_000m);
        snapshot.Source.ShouldBe("Paper");

        List<HoldingLine> lines = RiaJson.Deserialize<List<HoldingLine>>(snapshot.HoldingsJson);
        HoldingLine btc = lines.Single(l => l.Asset == "BTC");
        btc.Instrument.ShouldBe("Spot");
        btc.Symbol.ShouldBe("BTC");
        btc.Quantity.ShouldBe(0.1m);
        btc.PriceUsd.ShouldBe(50_000m);
        btc.ValueUsd.ShouldBe(5_000m);
        btc.Weight.ShouldBe(0.5m);
        btc.TargetWeight.ShouldBe(0.5m);
        lines.Single(l => l.Asset == "USDT").TargetWeight.ShouldBe(0.2m); // model USDC → account USDT
        HoldingLine eth = lines.Single(l => l.Asset == "ETH"); // targeted, not held: drift is visible
        eth.Quantity.ShouldBe(0m);
        eth.TargetWeight.ShouldBe(0.3m);

        using JsonDocument json = JsonDocument.Parse(snapshot.HoldingsJson);
        json.RootElement.ValueKind.ShouldBe(JsonValueKind.Array);
        JsonElement first = json.RootElement[0];
        first.TryGetProperty("asset", out _).ShouldBeTrue();
        first.TryGetProperty("instrument", out _).ShouldBeTrue();
        first.TryGetProperty("targetWeight", out _).ShouldBeTrue();
        first.TryGetProperty("valueUsd", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task Perp_unrealised_pnl_counts_in_nav_and_the_perp_line_carries_signed_notional()
    {
        ModelDefinition definition = ExecutionFixture.Balanced();
        definition.Perp = new PerpSleeve { Mode = "basis", Assets = ["BTC"], HedgeRatio = 1m };
        int accountId = _fixture.SeedAccount(
            definition,
            spot: new Dictionary<string, decimal> { ["USDT"] = 5_000m, ["BTC"] = 0.1m },
            perps: new Dictionary<string, decimal> { ["BTC"] = -0.1m }, // short from 48,000 (fixture), now 50,000
            derivativesAllowed: true
        );

        await RunAsync();

        await using RiaDbContext db = _fixture.NewDb();
        RiaPositionSnapshot snapshot = await db.PositionSnapshots.SingleAsync(s => s.AccountId == accountId);
        snapshot.NavUsd.ShouldBe(10_000m - 200m);
        HoldingLine perp = RiaJson.Deserialize<List<HoldingLine>>(snapshot.HoldingsJson).Single(l => l.Instrument == "Perp");
        perp.Quantity.ShouldBe(-0.1m);
        perp.ValueUsd.ShouldBe(-5_000m);
        perp.Weight.ShouldBe(Math.Round(-5_000m / 9_800m, 8));
        perp.TargetWeight.ShouldBe(-0.5m);
    }

    [Fact]
    public async Task Closed_and_unsubscribed_accounts_are_not_valued_but_demo_accounts_are()
    {
        // Changed from Katalepsis (Demo_closed_and_unsubscribed_accounts_are_not_valued): example accounts stand on real prices
        // here, so the valuation job no longer leaves them out; closed and unsubscribed accounts are still skipped.
        _fixture.SeedAccount(ExecutionFixture.Balanced(), isDemo: true);
        int closed = _fixture.SeedAccount(ExecutionFixture.Balanced());
        int unsubscribed = _fixture.SeedAccount(ExecutionFixture.Balanced());
        await using (RiaDbContext db = _fixture.NewDb())
        {
            (await db.Accounts.SingleAsync(a => a.Id == closed)).Stage = RiaAccountStage.Closed;
            (await db.Subscriptions.SingleAsync(s => s.AccountId == unsubscribed)).EndedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        (await RunAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Held_asset_without_a_price_skips_the_snapshot()
    {
        _fixture.SeedAccount(ExecutionFixture.Balanced(), spot: new Dictionary<string, decimal> { ["USDT"] = 5_000m, ["XYZ"] = 10m });

        (await RunAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Paper_account_with_a_linked_wallet_is_valued_from_the_venue_not_the_paper_ledger()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            ExecutionMode.Paper,
            spot: new Dictionary<string, decimal> { ["USDT"] = 100_000m }, // typed paper cash, must not show
            wallets: [ExecutionFixture.Link(5, RiaMarketCodes.BinanceTestnet)]
        );
        await using RiaDbContext db = _fixture.NewDb();
        IVenueGateway venue = _fixture.VenueGateway(
            ExecutionMode.Testnet,
            new VenueHoldings { SpotQuantities = new Dictionary<string, decimal> { ["USDT"] = 1_000m, ["BTC"] = 0.02m } }
        );

        (await _fixture.Valuation(db, _fixture.Factory(db, testnet: venue)).RunAsync(CancellationToken.None)).ShouldBe(1);

        await using RiaDbContext read = _fixture.NewDb();
        RiaPositionSnapshot snapshot = await read.PositionSnapshots.SingleAsync(s => s.AccountId == accountId);
        snapshot.NavUsd.ShouldBe(2_000m);
        snapshot.Source.ShouldBe("Venue");
        await venue.Received(1).GetHoldingsAsync(Arg.Any<RiaAccount>(), Arg.Is<IReadOnlyList<RiaAccountWallet>>(w => w.Single().WalletId == 5), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Account_without_a_model_but_with_a_wallet_is_valued_without_targets()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            ExecutionMode.Live,
            wallets: [ExecutionFixture.Link(7, RiaMarketCodes.Kucoin)],
            subscribe: false
        );
        await using RiaDbContext db = _fixture.NewDb();
        IVenueGateway venue = _fixture.VenueGateway(
            ExecutionMode.Live,
            new VenueHoldings { SpotQuantities = new Dictionary<string, decimal> { ["USDT"] = 500m, ["ETH"] = 2m, ["SOL"] = 0m } }
        );

        (await _fixture.Valuation(db, _fixture.Factory(db, live: venue)).RunAsync(CancellationToken.None)).ShouldBe(1);

        await using RiaDbContext read = _fixture.NewDb();
        RiaPositionSnapshot snapshot = await read.PositionSnapshots.SingleAsync(s => s.AccountId == accountId);
        snapshot.NavUsd.ShouldBe(5_500m);
        snapshot.Source.ShouldBe("Venue");
        List<HoldingLine> lines = RiaJson.Deserialize<List<HoldingLine>>(snapshot.HoldingsJson);
        lines.ShouldAllBe(l => l.TargetWeight == null);
        lines.Single(l => l.Asset == "ETH").Weight.ShouldBe(5_000m / 5_500m, 0.00000001m);
        _fixture.Engine.DidNotReceive().Calculate(Arg.Any<ModelDefinition>(), Arg.Any<MarketSnapshot>(), Arg.Any<AccountState>(), Arg.Any<Func<string, ModelDefinition?>?>());
    }

    [Fact]
    public async Task Account_without_a_model_and_without_a_wallet_is_skipped_by_the_job_but_valued_from_the_paper_ledger_on_request()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced(), subscribe: false);

        (await RunAsync()).ShouldBe(0);

        // after the last wallet is unlinked the venue snapshot must not linger: the direct call falls back to the paper ledger
        await using RiaDbContext db = _fixture.NewDb();
        RiaPositionSnapshot? snapshot = await _fixture.Valuation(db).ValueAccountAsync(accountId, CancellationToken.None);
        snapshot.ShouldNotBeNull();
        snapshot.Source.ShouldBe("Paper");
        snapshot.NavUsd.ShouldBe(10_000m);
    }

    [Fact]
    public async Task Demo_accounts_are_valued_like_any_other_account_with_a_wallet()
    {
        // Changed from Katalepsis (Demo_accounts_are_never_valued_even_with_a_wallet): ValuationService no longer skips demo accounts.
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            wallets: [ExecutionFixture.Link(5, RiaMarketCodes.BinanceTestnet)],
            isDemo: true
        );
        await using RiaDbContext db = _fixture.NewDb();
        IVenueGateway venue = _fixture.VenueGateway(ExecutionMode.Testnet, new VenueHoldings());

        (await _fixture.Valuation(db, _fixture.Factory(db, testnet: venue)).ValueAccountAsync(accountId, CancellationToken.None)).ShouldNotBeNull();

        await venue.Received(1).GetHoldingsAsync(Arg.Any<RiaAccount>(), Arg.Any<IReadOnlyList<RiaAccountWallet>>(), Arg.Any<CancellationToken>());
        (await db.PositionSnapshots.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Holdings_source_is_the_wallets_venue_for_paper_accounts_and_the_mode_otherwise()
    {
        var paper = new RiaAccount { Id = 1, Mode = ExecutionMode.Paper };
        List<RiaAccountWallet> mixed = [ExecutionFixture.Link(1, RiaMarketCodes.BinanceTestnet), ExecutionFixture.Link(2, RiaMarketCodes.Kucoin, WalletRole.Perp)];

        Should.Throw<HoldingsSourceException>(() => HoldingsSource.For(paper, mixed));
        HoldingsSource.For(paper, [ExecutionFixture.Link(1, RiaMarketCodes.BinanceTestnet)]).ShouldBe(ExecutionMode.Testnet);
        HoldingsSource.For(paper, [ExecutionFixture.Link(2, RiaMarketCodes.Kucoin)]).ShouldBe(ExecutionMode.Live);
        HoldingsSource.For(paper, []).ShouldBe(ExecutionMode.Paper);
        RiaAccountWallet inactive = ExecutionFixture.Link(3, RiaMarketCodes.Kucoin);
        inactive.IsActive = false;
        HoldingsSource.For(paper, [inactive]).ShouldBe(ExecutionMode.Paper);

        // a Testnet account with a live wallet keeps its Testnet gateway: the MODE_VENUE pre-trade check reports the mismatch
        var testnet = new RiaAccount { Id = 2, Mode = ExecutionMode.Testnet };
        HoldingsSource.For(testnet, [ExecutionFixture.Link(2, RiaMarketCodes.Kucoin)]).ShouldBe(ExecutionMode.Testnet);
        HoldingsSource.For(new RiaAccount { Id = 3, Mode = ExecutionMode.Live }, []).ShouldBe(ExecutionMode.Live);
        await Task.CompletedTask;
    }
}
