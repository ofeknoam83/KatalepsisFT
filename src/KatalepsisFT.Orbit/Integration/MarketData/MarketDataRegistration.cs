// Copied from Katalepsis Horizen.Ria/Integration/MarketData/MarketDataRegistration.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KatalepsisFT.Orbit.Integration.MarketData;

/// <summary>Registers the public market-data clients and providers (new service types only, all additive).</summary>
internal static class MarketDataRegistration
{
    public static void Register(IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddHttpClient(MarketDataHttpClients.Binance, c => Configure(c, BinancePublicClient.SpotBaseUrl));
        services.AddHttpClient(MarketDataHttpClients.BinanceFutures, c => Configure(c, BinancePublicClient.FuturesBaseUrl));
        services.AddHttpClient(MarketDataHttpClients.Deribit, c => Configure(c, "https://www.deribit.com"));
        services.TryAddTransient<BinancePublicClient>();
        services.TryAddTransient<DeribitPublicClient>();
        services.TryAddTransient<MarketCapRanking>();
        services.TryAddTransient<IMarketSnapshotProvider, LiveMarketSnapshotProvider>();
        services.TryAddTransient<IHistoricalMarketData, HistoricalMarketDataLoader>();
    }

    private static void Configure(HttpClient client, string baseUrl)
    {
        client.BaseAddress = new Uri(baseUrl);
        client.Timeout = MarketDataHttpClients.Timeout;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KatalepsisFT.Orbit/1.0");
    }
}
