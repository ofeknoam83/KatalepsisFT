// Copied from Katalepsis Horizen.Ria.Tests/Execution/RevalueAccountTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

/// <summary>POST accounts/{id}/valuation: an on-demand snapshot instead of waiting for the hourly job.</summary>
public sealed class RevalueAccountTests : IDisposable
{
    private readonly ExecutionFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private async Task<IRequestEvent> RevalueAsync(int accountId, IVenueGateway? live = null)
    {
        await using RiaDbContext db = _fixture.NewDb();
        var handler = new RevalueAccountCommandHandler(
            db,
            _fixture.Valuation(db, live is null ? null : _fixture.Factory(db, live: live)),
            new RiaReadModel(db, []),
            NullLogger<RevalueAccountCommandHandler>.Instance
        );
        return await handler.Handle(new RevalueAccountCommand(accountId), CancellationToken.None);
    }

    [Fact]
    public async Task Writes_a_snapshot_from_the_linked_wallet_and_returns_the_account_with_the_new_nav()
    {
        int accountId = _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            ExecutionMode.Paper,
            spot: new Dictionary<string, decimal> { ["USDT"] = 100_000m },
            wallets: [ExecutionFixture.Link(7, RiaMarketCodes.Kucoin)],
            subscribe: false
        );
        IVenueGateway venue = _fixture.VenueGateway(
            ExecutionMode.Live,
            new VenueHoldings { SpotQuantities = new Dictionary<string, decimal> { ["USDT"] = 250m, ["BTC"] = 0.01m } }
        );

        AccountDetail detail = (await RevalueAsync(accountId, venue)).ShouldBeOfType<ContentEvent<AccountDetail>>().GetData();

        detail.NavUsd.ShouldBe(750m);
        detail.DriftStatus.ShouldBe(DriftStatus.NoModel);
        detail.Holdings.Select(h => h.Asset).ShouldBe(["BTC", "USDT"], ignoreOrder: true);
        await using RiaDbContext db = _fixture.NewDb();
        (await db.PositionSnapshots.SingleAsync(s => s.AccountId == accountId)).Source.ShouldBe("Venue");
    }

    [Fact]
    public async Task Paper_account_without_wallets_is_valued_from_the_paper_ledger()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced(), spot: new Dictionary<string, decimal> { ["USDT"] = 4_000m, ["BTC"] = 0.1m });

        AccountDetail detail = (await RevalueAsync(accountId)).ShouldBeOfType<ContentEvent<AccountDetail>>().GetData();

        detail.NavUsd.ShouldBe(9_000m);
        await using RiaDbContext db = _fixture.NewDb();
        (await db.PositionSnapshots.SingleAsync(s => s.AccountId == accountId)).Source.ShouldBe("Paper");
    }

    [Fact]
    public async Task Account_without_model_or_wallet_is_valued_from_the_paper_ledger_while_unknown_accounts_are_refused_and_demo_accounts_are_valued()
    {
        int bare = _fixture.SeedAccount(ExecutionFixture.Balanced(), subscribe: false);
        int demo = _fixture.SeedAccount(ExecutionFixture.Balanced(), isDemo: true);

        (await RevalueAsync(bare)).ShouldBeOfType<ContentEvent<AccountDetail>>().GetData().NavUsd.ShouldBe(10_000m);
        // Changed from Katalepsis, which answers a Conflict for demo accounts: here they stand on real prices and are valued like any other.
        (await RevalueAsync(demo)).ShouldBeOfType<ContentEvent<AccountDetail>>().GetData().NavUsd.ShouldBe(10_000m);
        (await RevalueAsync(999)).ShouldBeOfType<NotFoundEvent>();
    }

    [Fact]
    public async Task A_venue_client_failure_is_reported_without_its_text_but_module_reasons_are_shown()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced(), ExecutionMode.Live, wallets: [ExecutionFixture.Link(7, RiaMarketCodes.Kucoin)]);
        IVenueGateway venue = Substitute.For<IVenueGateway>();
        venue
            .GetHoldingsAsync(Arg.Any<RiaAccount>(), Arg.Any<IReadOnlyList<RiaAccountWallet>>(), Arg.Any<CancellationToken>())
            .Returns<VenueHoldings>(_ => throw new HttpRequestException("api key 1234 rejected"));

        ConflictEvent hidden = (await RevalueAsync(accountId, venue)).ShouldBeOfType<ConflictEvent>();
        hidden.GetReason().ShouldNotContain("1234");

        venue
            .GetHoldingsAsync(Arg.Any<RiaAccount>(), Arg.Any<IReadOnlyList<RiaAccountWallet>>(), Arg.Any<CancellationToken>())
            .Returns<VenueHoldings>(_ => throw new InvalidOperationException("response body: {\"key\":\"5678\"}"));
        (await RevalueAsync(accountId, venue)).ShouldBeOfType<ConflictEvent>().GetReason().ShouldNotContain("5678");

        venue
            .GetHoldingsAsync(Arg.Any<RiaAccount>(), Arg.Any<IReadOnlyList<RiaAccountWallet>>(), Arg.Any<CancellationToken>())
            // Changed from Katalepsis: its VenueSetupException (exchange gateway) does not exist here; HoldingsSourceException is the
            // remaining module-authored failure the handler shows.
            .Returns<VenueHoldings>(_ => throw new HoldingsSourceException("Could not connect to Kucoin with wallet 7."));

        ConflictEvent shown = (await RevalueAsync(accountId, venue)).ShouldBeOfType<ConflictEvent>();
        shown.GetReason().ShouldContain("Could not connect to Kucoin with wallet 7.");
        await using RiaDbContext db = _fixture.NewDb();
        (await db.PositionSnapshots.CountAsync()).ShouldBe(0);
    }
}
