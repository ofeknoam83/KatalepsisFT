// Copied from Katalepsis Horizen.Ria.Tests/Engine/MarketData/ProviderTests.cs at commit 9847e4f.
using System.Net;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Integration.MarketData;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Engine.MarketData;

internal sealed class ProviderFixture
{
    public static readonly DateTime Now = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);

    public ProviderFixture()
    {
        var time = new FixedTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero));
        var cache = new MemoryCache(new MemoryCacheOptions());
        IHttpClientFactory factory = Handler.Factory();
        Binance = new BinancePublicClient(factory, cache, time);
        Deribit = new DeribitPublicClient(factory, cache, time);
        Caps = new MarketCapRanking(factory, cache, NullLogger<MarketCapRanking>.Instance);
        Live = new LiveMarketSnapshotProvider(Binance, Deribit, Caps, Catalogue, NullLogger<LiveMarketSnapshotProvider>.Instance, time);
        Historical = new HistoricalMarketDataLoader(Binance, Deribit, Caps, Catalogue, NullLogger<HistoricalMarketDataLoader>.Instance);
    }

    public FakeHttpMessageHandler Handler { get; } = new();
    public ModelCatalogue Catalogue { get; } = new();
    public BinancePublicClient Binance { get; }
    public DeribitPublicClient Deribit { get; }
    public MarketCapRanking Caps { get; }
    public LiveMarketSnapshotProvider Live { get; }
    public HistoricalMarketDataLoader Historical { get; }

    public ModelDefinition Model(string code) => Catalogue.Find(code)!.Definition;

    /// <summary>Daily klines for 200 days up to and including today (the last row is the live, incomplete day).</summary>
    public ProviderFixture Klines(string asset, decimal last)
    {
        List<decimal> closes = EngineTestData.Walk(last, 200, 0.0003, 0.03, asset.Sum(c => c));
        Handler.Klines(asset, Now.Date.AddDays(-199), closes);
        return this;
    }

    /// <summary>
    /// Changed from Katalepsis: the ranking has no CoinMarketCap client; it multiplies the stored circulating supply by
    /// the price on Binance's 24-hour ticker. This serves that ticker (last price and traded value in USDT per pair).
    /// </summary>
    public ProviderFixture Tickers(params (string Symbol, decimal Price)[] pairs)
    {
        string rows = string.Join(
            ",",
            pairs.Select(p =>
                $"{{\"symbol\":\"{p.Symbol}USDT\",\"lastPrice\":\"{p.Price.ToString(System.Globalization.CultureInfo.InvariantCulture)}\",\"quoteVolume\":\"900000000\"}}"
            )
        );
        Handler.On("/api/v3/ticker/24hr", "[" + rows + "]");
        return this;
    }
}

public class LiveMarketSnapshotProviderTests
{
    [Fact]
    public async Task Static_model_fetches_only_its_assets_and_prices_cash_at_one()
    {
        var fixture = new ProviderFixture().Klines("BTC", 100_000m).Klines("ETH", 4_000m).Klines("SOL", 200m);

        MarketSnapshot snapshot = await fixture.Live.GetAsync(fixture.Model("core-balanced"), CancellationToken.None);

        snapshot.Prices.Keys.ShouldBe(["BTC", "ETH", "SOL", "USDC"], ignoreOrder: true);
        snapshot.Prices["USDC"].ShouldBe(1m);
        snapshot.Prices["BTC"].ShouldBe(100_000m);
        snapshot.DailyCloses["BTC"].Count.ShouldBe(snapshot.DailyCloses["ETH"].Count);
        snapshot.AsOf.ShouldBe(ProviderFixture.Now);
        snapshot.MarketCaps.ShouldBeEmpty();
        snapshot.OptionChain.ShouldBeEmpty();
        // Changed from Katalepsis: spot market data is read from Binance's public data host, not api.binance.com.
        fixture.Handler.Requests.ShouldAllBe(u => u.Host == "data-api.binance.vision");
        fixture.Handler.Requests.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Missing_required_price_fails_clearly()
    {
        var fixture = new ProviderFixture().Klines("BTC", 100_000m).Klines("ETH", 4_000m);
        fixture.Handler.Unlisted("SOL");

        MarketDataUnavailableException error = await Should.ThrowAsync<MarketDataUnavailableException>(
            () => fixture.Live.GetAsync(fixture.Model("core-balanced"), CancellationToken.None)
        );
        error.Message.ShouldContain("SOL");
    }

    [Fact]
    public async Task Index_model_ranks_from_supply_and_binance_prices_and_drops_untradable_candidates()
    {
        // Changed from Katalepsis: the ranking is the stored circulating supply times the Binance ticker price (MarketCapRanking),
        // not a CoinMarketCap listing. Only pairs Binance lists get ranked, so WBTC (not in the supply table) cannot appear.
        var fixture = new ProviderFixture()
            .Tickers(("BTC", 100_000m), ("ETH", 4_000m), ("USDT", 1m), ("XRP", 2.5m), ("DOGE", 0.2m), ("HYPE", 30m), ("SOL", 200m))
            .Klines("BTC", 100_000m)
            .Klines("ETH", 4_000m)
            .Klines("XRP", 2.5m)
            .Klines("SOL", 200m);
        fixture.Handler.Unlisted("HYPE"); // on the ticker (so ranked) but its klines are not served: untradable

        MarketSnapshot snapshot = await fixture.Live.GetAsync(fixture.Model("top10-cap"), CancellationToken.None);

        snapshot.MarketCaps.Select(c => c.Symbol).ShouldNotContain("HYPE");
        snapshot.MarketCaps.Single(c => c.Symbol == "USDT").Categories.ShouldContain("stablecoin");
        snapshot.MarketCaps.Single(c => c.Symbol == "DOGE").Categories.ShouldContain("meme");
        // Changed since the port: the volume is the larger of the stored market-wide figure and Binance's own (here 900M), see MarketCapRanking.Rank.
        snapshot.MarketCaps.Single(c => c.Symbol == "BTC").AverageDailyVolumeUsd.ShouldBe(37_964_024_698m);
        snapshot.MarketCaps.Select(c => c.Symbol).First().ShouldBe("BTC");
        snapshot.Prices.Keys.ShouldBe(["BTC", "ETH", "XRP", "SOL", "USDC"], ignoreOrder: true);
        fixture.Handler.Requests.ShouldNotContain(u => u.ToString().Contains("DOGEUSDT"));

        TargetPortfolio target = TargetEngine.CreateDefault(fixture.Catalogue).Calculate(fixture.Model("top10-cap"), snapshot, EngineTestData.Account());
        target.ShouldBeValid();
        target.SpotWeights.Keys.ShouldBe(["BTC", "ETH", "XRP", "SOL", "USDC"], ignoreOrder: true);
    }

    [Fact]
    public async Task Perp_model_adds_annualised_funding_and_survives_missing_funding()
    {
        var fixture = new ProviderFixture().Klines("BTC", 100_000m).Klines("ETH", 4_000m).Klines("SOL", 200m);
        List<(DateTime, decimal)> events = Enumerable.Range(0, 21).Select(i => (ProviderFixture.Now.AddDays(-7).AddHours(8 * i), 0.0002m)).ToList();
        fixture.Handler.On("fundingRate?symbol=BTCUSDT", Payloads.Funding(events));
        fixture.Handler.On("fundingRate?symbol=ETHUSDT", Payloads.InvalidSymbol, HttpStatusCode.BadRequest);

        MarketSnapshot snapshot = await fixture.Live.GetAsync(fixture.Model("hedged-core"), CancellationToken.None);

        snapshot.FundingAnnualized["BTC"].ShouldBe(0.219m, 1e-12m);
        snapshot.FundingAnnualized.ContainsKey("ETH").ShouldBeFalse();
        snapshot.Prices.Keys.ShouldBe(["BTC", "ETH", "SOL", "USDC"], ignoreOrder: true);
    }

    [Fact]
    public async Task Option_model_adds_chain_and_dvol_and_tolerates_their_absence()
    {
        var expiry = new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
        var fixture = new ProviderFixture().Klines("BTC", 100_000m);
        fixture
            .Handler.On("/get_instruments?currency=BTC", Payloads.DeribitInstruments(("BTC-27NOV26-110000-C", "BTC", 110_000m, "call", expiry)))
            .On("/get_book_summary_by_currency?currency=BTC", Payloads.DeribitBook(("BTC-27NOV26-110000-C", 0.02m, 100_000m, 55m)))
            .On("/get_volatility_index_data?currency=BTC", Payloads.Dvol((ProviderFixture.Now.Date, 55m)));

        MarketSnapshot snapshot = await fixture.Live.GetAsync(fixture.Model("btc-covered-call"), CancellationToken.None);

        snapshot.OptionChain.ShouldHaveSingleItem().InstrumentName.ShouldBe("BTC-27NOV26-110000-C");
        snapshot.VolatilityIndex["BTC"].ShouldBe(0.55m);
        TargetPortfolio target = TargetEngine.CreateDefault().Calculate(fixture.Model("btc-covered-call"), snapshot, EngineTestData.Account());
        target.OptionLegs.ShouldHaveSingleItem().InstrumentName.ShouldBe("BTC-27NOV26-110000-C");

        var empty = new ProviderFixture().Klines("BTC", 100_000m);
        MarketSnapshot withoutOptions = await empty.Live.GetAsync(empty.Model("btc-covered-call"), CancellationToken.None);
        withoutOptions.OptionChain.ShouldBeEmpty();
        withoutOptions.VolatilityIndex.ShouldBeEmpty();
        TargetEngine.CreateDefault().Calculate(empty.Model("btc-covered-call"), withoutOptions, EngineTestData.Account()).OptionLegs.ShouldHaveSingleItem();
    }
}

public class HistoricalMarketDataLoaderTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2026, 3, 31, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Closes_are_aligned_on_every_day_with_nulls_before_listing()
    {
        var fixture = new ProviderFixture();
        fixture.Handler.Klines("BTC", Start, EngineTestData.Line(90_000m, 100_000m, 90));
        fixture.Handler.Klines("ETH", Start.AddDays(10), EngineTestData.Line(3_000m, 4_000m, 80));

        HistoricalDataset data = await fixture.Historical.LoadAsync(fixture.Model("btc-eth-70-30"), Start, End, CancellationToken.None);

        data.Dates.Count.ShouldBe(90);
        data.Dates[0].ShouldBe(Start);
        data.Closes["BTC"].ShouldAllBe(v => v != null);
        data.Closes["ETH"].Take(10).ShouldAllBe(v => v == null);
        data.Closes["ETH"][10].ShouldBe(3_000m);
        data.Closes["USDC"].ShouldAllBe(v => v == 1m);
        data.Notes.ShouldContain(n => n.StartsWith("ETH: no Binance prices before"));
        data.MarketCaps.ShouldBeEmpty();
    }

    [Fact]
    public async Task Funding_history_is_summed_per_day_and_annualised()
    {
        var fixture = new ProviderFixture();
        fixture.Handler.Klines("BTC", Start, EngineTestData.Line(90_000m, 100_000m, 90));
        List<(DateTime, decimal)> events = Enumerable.Range(0, 90 * 3).Select(i => (Start.AddHours(8 * i), 0.0001m)).ToList();
        fixture.Handler.On("/fapi/v1/fundingRate", Payloads.Funding(events));

        HistoricalDataset data = await fixture.Historical.LoadAsync(fixture.Model("btc-basis-yield"), Start, End, CancellationToken.None);

        data.FundingAnnualized["BTC"][0].ShouldBe(0.1095m);
        data.FundingAnnualized["BTC"].ShouldAllBe(v => v == 0.1095m);
    }

    [Fact]
    public async Task Option_models_load_dvol_and_note_the_approximation()
    {
        var fixture = new ProviderFixture();
        fixture.Handler.Klines("BTC", Start, EngineTestData.Line(90_000m, 100_000m, 90));
        fixture.Handler.On("/get_volatility_index_data?currency=BTC", Payloads.Dvol((Start, 60m), (Start.AddDays(1), 58m)));

        HistoricalDataset data = await fixture.Historical.LoadAsync(fixture.Model("bitcoin-collar"), Start, End, CancellationToken.None);

        data.VolatilityIndex["BTC"][0].ShouldBe(0.60m);
        data.VolatilityIndex["BTC"][1].ShouldBe(0.58m);
        data.VolatilityIndex["BTC"][2].ShouldBeNull();
        data.Notes.ShouldContain(n => n.Contains("Black-Scholes"));
    }

    [Fact]
    public async Task Index_without_historical_caps_applies_todays_ranking_to_the_whole_period_and_flags_it()
    {
        // Changed from Katalepsis: historical rankings are never available here (no CoinMarketCap), so this is the only index path.
        var fixture = new ProviderFixture().Tickers(("BTC", 100_000m), ("ETH", 4_000m));
        fixture.Handler.Klines("BTC", Start, EngineTestData.Line(90_000m, 100_000m, 90));
        fixture.Handler.Klines("ETH", Start, EngineTestData.Line(3_000m, 4_000m, 90));

        HistoricalDataset data = await fixture.Historical.LoadAsync(fixture.Model("top10-cap"), Start, End, CancellationToken.None);

        // The engine needs a ranking on every day: today's stands in (approximate), so the run can complete instead of failing.
        data.MarketCaps.Count.ShouldBe(1);
        data.MarketCaps[0].AsOf.ShouldBe(data.Dates[0]);
        data.MarketCaps[0].Ranking.Where(c => !c.Categories.Contains("stablecoin")).Select(c => c.Symbol).ShouldBe(["BTC", "ETH"]);
        data.MarketCapsAreApproximate.ShouldBeTrue();
        data.Notes.ShouldContain(n => n.Contains("Historical market caps are unavailable"));
        data.Closes.Keys.ShouldBe(["BTC", "ETH", "USDC"], ignoreOrder: true);
    }

    [Fact]
    public async Task End_before_start_is_rejected()
    {
        var fixture = new ProviderFixture();

        await Should.ThrowAsync<ArgumentException>(() => fixture.Historical.LoadAsync(fixture.Model("core-balanced"), End, Start, CancellationToken.None));
    }

    [Fact]
    public void Reconstitution_dates_follow_the_index_calendar()
    {
        List<DateTime> days = Enumerable.Range(0, 200).Select(i => new DateTime(2026, 1, 15).AddDays(i)).ToList();

        HistoricalMarketDataLoader.ReconstitutionDates("quarterly", days)
            .ShouldBe([new DateTime(2026, 1, 15), new DateTime(2026, 4, 1), new DateTime(2026, 7, 1)]);
        HistoricalMarketDataLoader.ReconstitutionDates("monthly", days).Count.ShouldBe(8); // 15 Jan + the 1st of Feb..Aug
    }
}

public class MarketDataRegistrationTests
{
    [Fact]
    public void The_module_registers_engine_catalogue_and_market_data()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRiaPlatform(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ORBIT_ENABLED"] = "false" })
                .Build()
        );
        using ServiceProvider provider = services.BuildServiceProvider();

        ITargetEngine engine = provider.GetRequiredService<ITargetEngine>();
        engine.SupportedKeys.Count.ShouldBe(18);
        provider.GetRequiredService<IModelCatalogue>().GetModels().Count.ShouldBe(26);
        provider.GetRequiredService<IMarketSnapshotProvider>().ShouldBeOfType<LiveMarketSnapshotProvider>();
        provider.GetRequiredService<IHistoricalMarketData>().ShouldBeOfType<HistoricalMarketDataLoader>();
        provider.GetServices<ITargetCalculator>().Count().ShouldBe(18);
    }
}

/// <summary>Written for Orbit: MarketCapRanking replaces Katalepsis' CoinMarketCap client and has no counterpart there.</summary>
public class MarketCapRankingTests
{
    [Fact]
    public void Rank_orders_by_supply_times_live_price_and_keeps_only_listed_pairs_and_stablecoins()
    {
        var live = new Dictionary<string, (decimal Price, decimal VolumeUsd)>
        {
            ["BTC"] = (100_000m, 5m),
            ["ETH"] = (4_000m, 99_000_000_000m),
            ["DOGE"] = (0.2m, 3m),
        };

        List<AssetMarketCap> ranking = MarketCapRanking.Rank(live);

        ranking.Select(c => c.Symbol).Where(s => s is "BTC" or "ETH" or "DOGE").ShouldBe(["BTC", "ETH", "DOGE"]);
        ranking.Select(c => c.Symbol).ShouldNotContain("SOL");
        ranking.Select(c => c.Symbol).ShouldContain("USDT");
        ranking.Select(c => c.Rank).ShouldBe(Enumerable.Range(1, ranking.Count));
        AssetMarketCap btc = ranking.Single(c => c.Symbol == "BTC");
        btc.MarketCapUsd.ShouldBe(20_123_006m * 100_000m);
        // the volume is the larger of the stored market-wide figure and the live one
        btc.AverageDailyVolumeUsd.ShouldBe(37_964_024_698m); // stored, larger than the live 5
        ranking.Single(c => c.Symbol == "ETH").AverageDailyVolumeUsd.ShouldBe(99_000_000_000m); // live, larger than the stored 13.2bn
        ranking.Single(c => c.Symbol == "DOGE").Categories.ShouldContain("meme");
    }

    [Fact]
    public void Rank_without_live_prices_uses_the_stored_prices_of_the_supply_day()
    {
        List<AssetMarketCap> ranking = MarketCapRanking.Rank(new Dictionary<string, (decimal, decimal)>());

        ranking.ShouldNotBeEmpty();
        ranking[0].Symbol.ShouldBe("BTC");
        ranking.Single(c => c.Symbol == "SOL").MarketCapUsd.ShouldBe(593_865_983m * 61.19m);
    }

    [Fact]
    public async Task Historical_rankings_are_never_available()
    {
        var fixture = new ProviderFixture();

        var result = await fixture.Caps.GetHistoricalAsync(["BTC"], new Dictionary<string, IReadOnlyList<string>>(), [ProviderFixture.Now], CancellationToken.None);

        result.Rankings.ShouldBeNull();
        result.Problem.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Latest_ranking_is_read_from_the_binance_ticker_and_cut_to_the_requested_count()
    {
        var fixture = new ProviderFixture().Tickers(("BTC", 100_000m), ("ETH", 4_000m), ("SOL", 200m));

        IReadOnlyList<AssetMarketCap> top = await fixture.Caps.GetLatestAsync(2, CancellationToken.None);

        top.Select(c => c.Symbol).ShouldBe(["BTC", "ETH"]);
        fixture.Handler.Requests.ShouldHaveSingleItem().AbsolutePath.ShouldBe("/api/v3/ticker/24hr");
    }
}
