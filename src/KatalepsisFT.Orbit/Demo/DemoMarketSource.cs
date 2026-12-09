using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Integration.MarketData;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Demo;

/// <summary>Real weekly prices and market caps for the example data: what each asset closed at on every weekly date, and its cap today.</summary>
internal sealed record DemoMarketData(IReadOnlyDictionary<string, decimal[]> WeeklyPrices, IReadOnlyDictionary<string, AssetMarketCap> MarketCaps);

/// <summary>
/// Written here, not copied. Katalepsis seeds its example accounts on invented prices and never values them again.
/// Here the example accounts are valued and traded like any paper account, so they have to stand on real prices:
/// this reads them from the same public sources the engine uses. When they cannot be read nothing is seeded, and
/// the next run tries again.
/// </summary>
public sealed class DemoMarketSource(BinancePublicClient binance, MarketCapRanking ranking, ILogger<DemoMarketSource> logger)
{
    /// <summary>How deep into the ranking index members are looked for.</summary>
    private const int RankingDepth = 45;

    internal async Task<DemoMarketData?> LoadAsync(DateTime[] dates, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<AssetMarketCap> caps = await ranking.GetLatestAsync(LiveMarketSnapshotProvider.RankingSize, cancellationToken);
            IEnumerable<string> ranked = caps
                .Where(c => !c.Categories.Contains(AssetCategories.Stablecoin) && !c.Categories.Contains(AssetCategories.Wrapped))
                .Take(RankingDepth)
                .Select(c => c.Symbol);
            List<string> symbols = DemoMarket
                .Assets.Where(a => !DemoMarket.CashAssets.Contains(a.Symbol) && a.Category != "wrapped")
                .Select(a => a.Symbol)
                .Concat(ranked)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            int days = (int)(dates[^1] - dates[0]).TotalDays + 10;
            var prices = new Dictionary<string, decimal[]>(StringComparer.OrdinalIgnoreCase);
            foreach (string symbol in symbols)
            {
                DailySeries? series;
                try
                {
                    series = await binance.GetRecentDailyAsync(symbol, days, cancellationToken);
                }
                catch (Exception e) when (e is MarketDataUnavailableException or System.Text.Json.JsonException or FormatException or IndexOutOfRangeException)
                {
                    // One asset that cannot be read is left out; it does not cost the rest their real prices.
                    logger.LogWarning("Orbit example data: no real prices for {Symbol} ({Reason}).", symbol, e.Message);
                    series = null;
                }

                if (series is null || series.Closes.Count == 0 || series.LatestPrice <= 0m)
                {
                    continue;
                }

                prices[symbol] = Weekly(series, dates);
            }

            // Without the two assets every model leans on there is no market to speak of.
            if (!prices.ContainsKey("BTC") || !prices.ContainsKey("ETH"))
            {
                logger.LogWarning("Orbit example data: no real prices for BTC and ETH.");
                return null;
            }

            return new DemoMarketData(prices, caps.Where(c => prices.ContainsKey(c.Symbol)).ToDictionary(c => c.Symbol, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is MarketDataUnavailableException or System.Text.Json.JsonException or FormatException)
        {
            logger.LogWarning("Orbit example data: real prices could not be read ({Reason}).", e.Message);
            return null;
        }
    }

    /// <summary>
    /// One price per weekly date: the last close on or before it, and today's price for the last date. An asset that
    /// started trading inside the period carries its first price back to the start, so it is flat until it existed.
    /// </summary>
    private static decimal[] Weekly(DailySeries series, DateTime[] dates)
    {
        var weekly = new decimal[dates.Length];
        int cursor = 0;
        decimal last = 0m;
        for (int t = 0; t < dates.Length; t++)
        {
            while (cursor < series.Days.Count && series.Days[cursor].Date <= dates[t].Date)
            {
                last = series.Closes[cursor];
                cursor++;
            }

            weekly[t] = last;
        }

        weekly[^1] = series.LatestPrice;
        decimal first = weekly.FirstOrDefault(p => p > 0m);
        for (int t = 0; t < weekly.Length && weekly[t] <= 0m; t++)
        {
            weekly[t] = first;
        }

        return weekly;
    }
}
