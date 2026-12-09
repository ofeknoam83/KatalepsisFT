// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.Demo;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Platform;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Integration.MarketData;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tax;
using KatalepsisFT.Orbit.Tests.Engine.MarketData;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

public class AccountDeletionTaxTests : IDisposable
{
    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task Deleting_an_account_deletes_its_tax_lots_gains_and_profile_and_only_those()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaAccount gone = Seed.Account(_t.Db, firm);
        RiaAccount kept = Seed.Account(_t.Db, firm);
        foreach (RiaAccount account in new[] { gone, kept })
        {
            _t.Db.TaxLots.Add(new RiaTaxLot { AccountId = account.Id, Asset = "BTC", AcquiredAt = DateTime.UtcNow, Quantity = 1m, RemainingQuantity = 1m, CostPerUnitUsd = 100m });
            _t.Db.RealisedGains.Add(new RiaRealisedGain { AccountId = account.Id, Asset = "BTC", FillId = account.Id, Quantity = 1m, AcquiredAt = DateTime.UtcNow, DisposedAt = DateTime.UtcNow, ProceedsUsd = 1m, CostUsd = 1m });
            _t.Db.TaxProfiles.Add(new RiaTaxProfile { AccountId = account.Id, LastFillId = 3 });
        }

        _t.Db.SaveChanges();
        _t.Db.ChangeTracker.Clear();

        IRequestEvent result = await new DeleteAccountCommandHandler(_t.Db, TestUsers.Admin(1)).Handle(new DeleteAccountCommand(gone.Id), default);

        result.ShouldBeOfType<NoContentEvent>();
        await using RiaDbContext db = _t.NewContext();
        (await db.TaxLots.Select(l => l.AccountId).ToListAsync()).ShouldBe([kept.Id]);
        (await db.RealisedGains.Select(l => l.AccountId).ToListAsync()).ShouldBe([kept.Id]);
        (await db.TaxProfiles.Select(l => l.AccountId).ToListAsync()).ShouldBe([kept.Id]);
    }
}

/// <summary>The example data stands on real prices: when they cannot be read, nothing is seeded.</summary>
public class DemoSeedWithoutRealPricesTests : IDisposable
{
    private static readonly DateTime AsOf = new(2026, 10, 26, 0, 0, 0, DateTimeKind.Utc);

    private readonly RiaTestDb _t = new();
    private readonly FakeHttpMessageHandler _http = new(); // every request answers 404

    public void Dispose() => _t.Dispose();

    private DemoSeeder Seeder(RiaDbContext db, bool withSource)
    {
        var time = new FixedTimeProvider(new DateTimeOffset(AsOf, TimeSpan.Zero));
        var cache = new MemoryCache(new MemoryCacheOptions());
        var binance = new BinancePublicClient(_http.Factory(), cache, time);
        var ranking = new MarketCapRanking(_http.Factory(), cache, NullLogger<MarketCapRanking>.Instance);
        return new DemoSeeder(db, new CatalogueSync(db, new ModelCatalogue()), withSource ? new DemoMarketSource(binance, ranking, NullLogger<DemoMarketSource>.Instance) : null);
    }

    [Fact]
    public async Task A_market_source_that_gives_no_real_prices_makes_seeding_throw_and_seed_nothing()
    {
        await Should.ThrowAsync<DemoDataUnavailableException>(() => Seeder(_t.Db, withSource: true).SeedAsync(AsOf, 1, default));

        await using RiaDbContext db = _t.NewContext();
        (await db.Firms.CountAsync()).ShouldBe(0);
        (await db.Accounts.CountAsync()).ShouldBe(0);
        (await db.Proposals.CountAsync()).ShouldBe(0);
        (await db.PositionSnapshots.CountAsync()).ShouldBe(0);
        (await db.AuditEvents.CountAsync(e => e.Type == "DemoSeeded")).ShouldBe(0);
    }

    [Fact]
    public async Task The_handler_answers_a_conflict_with_the_reason_and_no_other_error()
    {
        var handler = new SeedDemoCommandHandler(Seeder(_t.Db, withSource: true), TestUsers.Admin(1));

        IRequestEvent result = await handler.Handle(new SeedDemoCommand(), default);

        result.ShouldBeOfType<ConflictEvent>().GetReason().ShouldContain("Real prices could not be read");
    }

    [Fact]
    public async Task Without_a_market_source_it_still_seeds_on_the_invented_market()
    {
        DemoResultDto result = await Seeder(_t.Db, withSource: false).SeedAsync(AsOf, 1, default);

        result.Firms.ShouldBeGreaterThan(0);
        result.Accounts.ShouldBeGreaterThan(0);
        _http.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_run_that_finds_every_firm_in_place_reads_no_prices_and_does_not_throw()
    {
        DemoResultDto first = await Seeder(_t.Db, withSource: false).SeedAsync(AsOf, 1, default);

        await using RiaDbContext db = _t.NewContext();
        DemoResultDto second = await Seeder(db, withSource: true).SeedAsync(AsOf, 1, default);

        second.ShouldBe(first);
        _http.Requests.ShouldBeEmpty();
    }
}
