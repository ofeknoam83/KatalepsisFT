// Copied from Katalepsis Horizen.Ria.Tests/Engine/MarketData/FakeHttp.cs at commit 9847e4f.
using System.Globalization;
using System.Net;
using System.Text;
using KatalepsisFT.Orbit.Integration.MarketData;
using NSubstitute;

namespace KatalepsisFT.Orbit.Tests.Engine.MarketData;

/// <summary>Routes requests to canned responses by URL substring. Unknown URLs answer 404. No network.</summary>
internal sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly List<(Func<Uri, bool> Match, Func<Uri, HttpResponseMessage> Respond)> _routes = [];

    public List<Uri> Requests { get; } = [];

    public FakeHttpMessageHandler On(string urlPart, string json, HttpStatusCode status = HttpStatusCode.OK) =>
        On(u => u.ToString().Contains(urlPart, StringComparison.Ordinal), _ => Json(json, status));

    public FakeHttpMessageHandler On(Func<Uri, bool> match, Func<Uri, HttpResponseMessage> respond)
    {
        _routes.Add((match, respond));
        return this;
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Uri uri = request.RequestUri!;
        Requests.Add(uri);
        foreach ((Func<Uri, bool> match, Func<Uri, HttpResponseMessage> respond) in _routes)
        {
            if (match(uri))
            {
                return Task.FromResult(respond(uri));
            }
        }

        return Task.FromResult(Json("{\"msg\":\"not found\"}", HttpStatusCode.NotFound));
    }

    public IHttpClientFactory Factory()
    {
        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(this, disposeHandler: false));
        return factory;
    }
}

internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>JSON payloads shaped like the real public APIs.</summary>
internal static class Payloads
{
    public static long Ms(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    /// <summary>Binance klines: one row per day from <paramref name="firstDay"/>, closes as given.</summary>
    public static string Klines(DateTime firstDay, IReadOnlyList<decimal> closes)
    {
        IEnumerable<string> rows = closes.Select((close, i) =>
        {
            DateTime open = firstDay.Date.AddDays(i);
            string c = close.ToString(CultureInfo.InvariantCulture);
            return $"[{Ms(open)},\"{c}\",\"{c}\",\"{c}\",\"{c}\",\"1.0\",{Ms(open.AddDays(1)) - 1},\"1.0\",10,\"0.5\",\"0.5\",\"0\"]";
        });
        return "[" + string.Join(",", rows) + "]";
    }

    public static string Funding(IEnumerable<(DateTime Time, decimal Rate)> events) =>
        "["
        + string.Join(
            ",",
            events.Select(e =>
                $"{{\"symbol\":\"X\",\"fundingTime\":{Ms(e.Time)},\"fundingRate\":\"{e.Rate.ToString(CultureInfo.InvariantCulture)}\",\"markPrice\":\"1\"}}"
            )
        )
        + "]";

    public const string InvalidSymbol = "{\"code\":-1121,\"msg\":\"Invalid symbol.\"}";

    public static string DeribitInstruments(params (string Name, string Base, decimal Strike, string Type, DateTime Expiry)[] instruments) =>
        "{\"jsonrpc\":\"2.0\",\"result\":["
        + string.Join(
            ",",
            instruments.Select(i =>
                $"{{\"instrument_name\":\"{i.Name}\",\"base_currency\":\"{i.Base}\",\"strike\":{i.Strike.ToString(CultureInfo.InvariantCulture)},\"option_type\":\"{i.Type}\",\"expiration_timestamp\":{Ms(i.Expiry)},\"kind\":\"option\"}}"
            )
        )
        + "]}";

    public static string DeribitBook(params (string Name, decimal Mark, decimal Underlying, decimal Iv)[] rows) =>
        "{\"jsonrpc\":\"2.0\",\"result\":["
        + string.Join(
            ",",
            rows.Select(r =>
                $"{{\"instrument_name\":\"{r.Name}\",\"mark_price\":{r.Mark.ToString(CultureInfo.InvariantCulture)},\"underlying_price\":{r.Underlying.ToString(CultureInfo.InvariantCulture)},\"mark_iv\":{r.Iv.ToString(CultureInfo.InvariantCulture)},\"bid_price\":null,\"ask_price\":{r.Mark.ToString(CultureInfo.InvariantCulture)}}}"
            )
        )
        + "]}";

    public static string Dvol(params (DateTime Day, decimal Close)[] points) =>
        "{\"jsonrpc\":\"2.0\",\"result\":{\"data\":["
        + string.Join(",", points.Select(p => $"[{Ms(p.Day)},50,60,40,{p.Close.ToString(CultureInfo.InvariantCulture)}]"))
        + "],\"continuation\":null}}";
}

internal static class Clients
{
    public static (BinancePublicClient Binance, DeribitPublicClient Deribit) Create(FakeHttpMessageHandler handler, DateTime now)
    {
        var time = new FixedTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
        var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        IHttpClientFactory factory = handler.Factory();
        return (new BinancePublicClient(factory, cache, time), new DeribitPublicClient(factory, cache, time));
    }
}
