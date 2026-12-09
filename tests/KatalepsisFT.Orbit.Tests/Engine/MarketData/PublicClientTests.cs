// Copied from Katalepsis Horizen.Ria.Tests/Engine/MarketData/PublicClientTests.cs at commit 9847e4f.
using System.Net;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Integration.MarketData;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Engine.MarketData;

internal static class BinanceFake
{
    /// <summary>Serves klines of one asset like Binance: recent requests get the last `limit` rows, range requests are filtered and paged.</summary>
    public static FakeHttpMessageHandler Klines(this FakeHttpMessageHandler handler, string asset, DateTime firstDay, IReadOnlyList<decimal> closes) =>
        handler.On(
            u => u.AbsolutePath == "/api/v3/klines" && Query(u)["symbol"] == asset + "USDT",
            u =>
            {
                Dictionary<string, string> q = Query(u);
                int limit = int.Parse(q["limit"], System.Globalization.CultureInfo.InvariantCulture);
                var rows = closes.Select((c, i) => (Open: firstDay.Date.AddDays(i), Close: c)).ToList();
                if (q.TryGetValue("startTime", out string? start))
                {
                    long from = long.Parse(start, System.Globalization.CultureInfo.InvariantCulture);
                    long to = long.Parse(q["endTime"], System.Globalization.CultureInfo.InvariantCulture);
                    rows = rows.Where(r => Payloads.Ms(r.Open) >= from && Payloads.Ms(r.Open) <= to).Take(limit).ToList();
                }
                else
                {
                    rows = rows.TakeLast(limit).ToList();
                }

                return rows.Count == 0
                    ? FakeHttpMessageHandler.Json("[]")
                    : FakeHttpMessageHandler.Json(Payloads.Klines(rows[0].Open, rows.Select(r => r.Close).ToList()));
            }
        );

    public static FakeHttpMessageHandler Unlisted(this FakeHttpMessageHandler handler, string asset) =>
        handler.On($"symbol={asset}USDT", Payloads.InvalidSymbol, HttpStatusCode.BadRequest);

    public static Dictionary<string, string> Query(Uri uri) =>
        uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : string.Empty);
}

public class BinancePublicClientTests
{
    private static readonly DateTime Now = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Recent_daily_keeps_completed_days_and_uses_the_live_close_as_price()
    {
        var handler = new FakeHttpMessageHandler().Klines("BTC", new DateTime(2026, 10, 23), [100m, 101m, 102m, 103m, 104.5m]);
        (BinancePublicClient binance, _) = Clients.Create(handler, Now);

        DailySeries? series = await binance.GetRecentDailyAsync("btc", 4, CancellationToken.None);

        series.ShouldNotBeNull();
        series.Closes.ShouldBe([100m, 101m, 102m, 103m]);
        series.Days[^1].ShouldBe(new DateTime(2026, 10, 26));
        series.LatestPrice.ShouldBe(104.5m);
        handler.Requests.ShouldHaveSingleItem().ToString().ShouldContain("symbol=BTCUSDT&interval=1d&limit=5");
    }

    [Fact]
    public async Task Results_are_cached()
    {
        var handler = new FakeHttpMessageHandler().Klines("BTC", new DateTime(2026, 10, 23), [100m, 101m, 102m]);
        (BinancePublicClient binance, _) = Clients.Create(handler, Now);

        await binance.GetRecentDailyAsync("BTC", 2, CancellationToken.None);
        await binance.GetRecentDailyAsync("BTC", 2, CancellationToken.None);

        handler.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Unlisted_pair_is_null_and_server_errors_are_clear()
    {
        var handler = new FakeHttpMessageHandler().Unlisted("NOPE").On("symbol=ETHUSDT", "{\"msg\":\"down\"}", HttpStatusCode.InternalServerError);
        (BinancePublicClient binance, _) = Clients.Create(handler, Now);

        (await binance.GetRecentDailyAsync("NOPE", 10, CancellationToken.None)).ShouldBeNull();
        MarketDataUnavailableException error = await Should.ThrowAsync<MarketDataUnavailableException>(
            () => binance.GetRecentDailyAsync("ETH", 10, CancellationToken.None)
        );
        error.Message.ShouldContain("500");
    }

    [Fact]
    public async Task Daily_range_is_paged_by_1000_rows()
    {
        var first = new DateTime(2022, 1, 1);
        List<decimal> closes = Enumerable.Range(1, 1500).Select(i => (decimal)i).ToList();
        var handler = new FakeHttpMessageHandler().Klines("ETH", first, closes);
        (BinancePublicClient binance, _) = Clients.Create(handler, Now);

        DailySeries? series = await binance.GetDailyRangeAsync("ETH", first, first.AddDays(1499), CancellationToken.None);

        series!.Closes.Count.ShouldBe(1500);
        series.Closes[^1].ShouldBe(1500m);
        handler.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Funding_is_annualised_with_the_observed_interval()
    {
        List<(DateTime, decimal)> events = Enumerable.Range(0, 21).Select(i => (Now.AddDays(-7).AddHours(8 * i), 0.0001m)).ToList();
        var handler = new FakeHttpMessageHandler().On("/fapi/v1/fundingRate", Payloads.Funding(events));
        (BinancePublicClient binance, _) = Clients.Create(handler, Now);

        IReadOnlyList<(DateTime Time, decimal Rate)>? result = await binance.GetFundingAsync("BTC", Now.AddDays(-7), Now, CancellationToken.None);

        result!.Count.ShouldBe(21);
        BinancePublicClient.Annualise(result)!.Value.ShouldBe(0.1095m, 1e-12m);
        BinancePublicClient.Annualise([(Now, 0.0002m), (Now.AddHours(4), 0.0002m)])!.Value.ShouldBe(0.438m, 1e-12m);
        BinancePublicClient.Annualise([]).ShouldBeNull();
    }
}

public class DeribitPublicClientTests
{
    private static readonly DateTime Now = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Option_chain_converts_inverse_marks_to_usd_and_computes_deltas()
    {
        var expiry = new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
        var handler = new FakeHttpMessageHandler()
            .On(
                "/get_instruments?currency=BTC",
                Payloads.DeribitInstruments(
                    ("BTC-27NOV26-110000-C", "BTC", 110_000m, "call", expiry),
                    ("BTC-27NOV26-90000-P", "BTC", 90_000m, "put", expiry),
                    ("BTC-27NOV26-95000-P", "BTC", 95_000m, "put", expiry)
                )
            )
            .On(
                "/get_book_summary_by_currency?currency=BTC",
                Payloads.DeribitBook(("BTC-27NOV26-110000-C", 0.02m, 100_000m, 55m), ("BTC-27NOV26-90000-P", 0.015m, 100_000m, 60m))
            );
        (_, DeribitPublicClient deribit) = Clients.Create(handler, Now);

        IReadOnlyList<OptionQuote> chain = await deribit.GetOptionChainAsync("BTC", CancellationToken.None);

        chain.Count.ShouldBe(2);
        OptionQuote call = chain.Single(q => q.Right == OptionRight.Call);
        call.MarkPriceUsd.ShouldBe(2_000m);
        call.MarkIv.ShouldBe(0.55m);
        call.Expiry.ShouldBe(expiry);
        call.Delta!.Value.ShouldBeInRange(0.1m, 0.5m);
        call.BidUsd.ShouldBeNull();
        call.AskUsd.ShouldBe(2_000m);
        chain.Single(q => q.Right == OptionRight.Put).Delta!.Value.ShouldBeLessThan(0m);
    }

    [Fact]
    public async Task Volatility_index_is_returned_as_a_fraction()
    {
        var handler = new FakeHttpMessageHandler().On(
            "/get_volatility_index_data?currency=BTC",
            Payloads.Dvol((Now.Date.AddDays(-1), 52m), (Now.Date, 55m))
        );
        (_, DeribitPublicClient deribit) = Clients.Create(handler, Now);

        IReadOnlyList<(DateTime Day, decimal Value)> dvol = await deribit.GetVolatilityIndexAsync("BTC", Now.AddDays(-3), Now, CancellationToken.None);

        dvol.Select(p => p.Value).ShouldBe([0.52m, 0.55m]);
    }

    [Fact]
    public async Task Deribit_errors_are_clear()
    {
        var handler = new FakeHttpMessageHandler().On("/get_instruments", "{\"error\":{}}", HttpStatusCode.BadRequest);
        (_, DeribitPublicClient deribit) = Clients.Create(handler, Now);

        await Should.ThrowAsync<MarketDataUnavailableException>(() => deribit.GetOptionChainAsync("BTC", CancellationToken.None));
    }
}
