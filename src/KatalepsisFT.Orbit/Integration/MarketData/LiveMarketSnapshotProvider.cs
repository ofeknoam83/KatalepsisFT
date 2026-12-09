// Copied from Katalepsis Horizen.Ria/Integration/MarketData/LiveMarketSnapshotProvider.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Calculators;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Engine.Common;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Integration.MarketData;

/// <summary>
/// Live <see cref="MarketSnapshot"/> from public sources, fetching only what the definition needs:
/// prices and daily closes (Binance spot klines, USDT pairs), funding (Binance USDⓈ-M, trailing 7 days annualised),
/// market caps (existing CoinMarketCap client), option chain and DVOL (Deribit). Cash assets are priced at 1.
/// Required data (prices of weighted assets, market caps of an index) fails with <see cref="MarketDataUnavailableException"/>;
/// optional data (funding, option chain, DVOL, untradable index candidates) is left out and logged as a note.
/// </summary>
public sealed class LiveMarketSnapshotProvider(
    BinancePublicClient binance,
    DeribitPublicClient deribit,
    MarketCapRanking marketCaps,
    IModelCatalogue catalogue,
    ILogger<LiveMarketSnapshotProvider> logger,
    TimeProvider? timeProvider = null
) : IMarketSnapshotProvider
{
    /// <summary>Size of the CoinMarketCap ranking an index is built from.</summary>
    public const int RankingSize = 100;

    /// <summary>Extra eligible candidates priced beyond Count + BufferRanks, to replace untradable ones.</summary>
    public const int ExtraIndexCandidates = 5;

    private static readonly TimeSpan FundingWindow = TimeSpan.FromDays(7);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<MarketSnapshot> GetAsync(ModelDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        DateTime now = _time.GetUtcNow().UtcDateTime;
        DefinitionRequirements needs = DefinitionRequirements.For(definition, Resolve);
        foreach (string code in needs.UnresolvedBaseModels)
        {
            Note($"base model '{code}' is not in the catalogue; its data is not fetched");
        }

        var prices = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var closes = new Dictionary<string, IReadOnlyList<decimal>>(StringComparer.Ordinal);
        foreach (string asset in needs.SpotAssets)
        {
            DailySeries series =
                await binance.GetRecentDailyAsync(asset, needs.HistoryDays, cancellationToken)
                ?? throw new MarketDataUnavailableException($"No Binance {asset}/{BinancePublicClient.Quote} price: the pair is not listed.");
            prices[asset] = series.LatestPrice;
            closes[asset] = series.Closes;
        }

        IReadOnlyList<AssetMarketCap> caps = [];
        if (needs.Index is not null)
        {
            caps = await IndexUniverseAsync(needs.Index, needs, prices, closes, cancellationToken);
        }

        prices[needs.CashAsset] = 1m;
        Dictionary<string, decimal> funding = await FundingAsync(definition, needs, prices.Keys, now, cancellationToken);
        var chain = new List<OptionQuote>();
        var volatility = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (string underlying in needs.OptionUnderlyings)
        {
            await AddOptionDataAsync(underlying, now, chain, volatility, cancellationToken);
        }

        return new MarketSnapshot
        {
            AsOf = now,
            Prices = prices,
            DailyCloses = closes,
            MarketCaps = caps,
            FundingAnnualized = funding,
            OptionChain = chain,
            VolatilityIndex = volatility,
        };
    }

    private ModelDefinition? Resolve(string code) =>
        catalogue.GetModels().FirstOrDefault(m => string.Equals(m.Code, code, StringComparison.OrdinalIgnoreCase))?.Definition;

    /// <summary>
    /// The CMC top 100, with eligible candidates priced in rank order until Count + BufferRanks (+ a few spares) are tradable
    /// on Binance; eligible candidates that Binance does not list are removed from the ranking.
    /// </summary>
    private async Task<IReadOnlyList<AssetMarketCap>> IndexUniverseAsync(
        IndexRules rules,
        DefinitionRequirements needs,
        Dictionary<string, decimal> prices,
        Dictionary<string, IReadOnlyList<decimal>> closes,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<AssetMarketCap> ranking = await marketCaps.GetLatestAsync(RankingSize, cancellationToken);
        List<AssetMarketCap> eligible = IndexUniverse.Eligible(rules, ranking, needs.CashAsset);
        int wanted = Math.Max(1, rules.Count) + Math.Max(0, rules.BufferRanks) + ExtraIndexCandidates;
        var untradable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int tradable = 0;
        foreach (AssetMarketCap candidate in eligible)
        {
            if (tradable >= wanted)
            {
                break;
            }

            if (prices.ContainsKey(candidate.Symbol))
            {
                tradable++;
                continue;
            }

            DailySeries? series = await binance.GetRecentDailyAsync(candidate.Symbol, needs.HistoryDays, cancellationToken);
            if (series is null)
            {
                untradable.Add(candidate.Symbol);
                Note($"{candidate.Symbol} (rank {candidate.Rank}) is not listed on Binance; left out of the index universe");
                continue;
            }

            prices[candidate.Symbol] = series.LatestPrice;
            closes[candidate.Symbol] = series.Closes;
            tradable++;
        }

        return ranking.Where(c => !untradable.Contains(c.Symbol)).ToList();
    }

    private async Task<Dictionary<string, decimal>> FundingAsync(
        ModelDefinition definition,
        DefinitionRequirements needs,
        IEnumerable<string> pricedAssets,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var funding = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (definition.Perp is null)
        {
            return funding;
        }

        IEnumerable<string> assets = needs.FundingForAllSpotAssets
            ? pricedAssets.Where(a => !CashAssets.IsCash(a, needs.CashAsset)).ToList()
            : needs.FundingAssets;
        foreach (string asset in assets)
        {
            try
            {
                IReadOnlyList<(DateTime Time, decimal Rate)>? events = await binance.GetFundingAsync(asset, now - FundingWindow, now, cancellationToken);
                decimal? annualised = events is null ? null : BinancePublicClient.Annualise(events);
                if (annualised is null)
                {
                    Note($"no Binance perp funding for {asset}");
                    continue;
                }

                funding[asset] = annualised.Value;
            }
            catch (MarketDataUnavailableException e)
            {
                Note($"funding for {asset} unavailable: {e.Message}");
            }
        }

        return funding;
    }

    private async Task AddOptionDataAsync(
        string underlying,
        DateTime now,
        List<OptionQuote> chain,
        Dictionary<string, decimal> volatility,
        CancellationToken cancellationToken
    )
    {
        try
        {
            IReadOnlyList<OptionQuote> quotes = await deribit.GetOptionChainAsync(underlying, cancellationToken);
            chain.AddRange(quotes);
            if (quotes.Count == 0)
            {
                Note($"Deribit lists no {underlying} options; strikes and expiries are synthetic");
            }
        }
        catch (MarketDataUnavailableException e)
        {
            Note($"{underlying} option chain unavailable ({e.Message}); strikes and expiries are synthetic");
        }

        try
        {
            IReadOnlyList<(DateTime Day, decimal Value)> dvol = await deribit.GetVolatilityIndexAsync(underlying, now.AddDays(-3), now, cancellationToken);
            if (dvol.Count > 0)
            {
                volatility[underlying] = dvol[^1].Value;
            }
            else
            {
                Note($"no DVOL for {underlying}");
            }
        }
        catch (MarketDataUnavailableException e)
        {
            Note($"DVOL for {underlying} unavailable: {e.Message}");
        }
    }

    private void Note(string message) => logger.LogWarning("RIA market snapshot: {Note}", message);
}
