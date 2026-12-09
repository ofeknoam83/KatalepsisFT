// Copied from Katalepsis Horizen.Ria/Integration/MarketData/HistoricalMarketDataLoader.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Calculators;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Engine.Common;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Integration.MarketData;

/// <summary>
/// Daily history for backtests, aligned on every UTC day from start to end (inclusive). Dates are exactly the requested
/// range: callers that need warm-up for rolling windows request an earlier start (see <see cref="DefinitionRequirements.HistoryDays"/>).
/// Sources: Binance daily klines (paged), Binance funding (daily sum × 365), Deribit DVOL, and CoinMarketCap historical
/// quotes for index rankings at each reconstitution date. Gaps never fail the load: they become nulls and notes.
/// </summary>
public sealed class HistoricalMarketDataLoader(
    BinancePublicClient binance,
    DeribitPublicClient deribit,
    MarketCapRanking marketCaps,
    IModelCatalogue catalogue,
    ILogger<HistoricalMarketDataLoader> logger
) : IHistoricalMarketData
{
    /// <summary>Longest range a single load accepts (about 10 years).</summary>
    public const int MaxDays = 3700;

    public async Task<HistoricalDataset> LoadAsync(ModelDefinition definition, DateTime start, DateTime end, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        DateTime first = start.Date;
        DateTime last = end.Date;
        if (last < first)
        {
            throw new ArgumentException("The backtest end is before its start.", nameof(end));
        }

        int dayCount = (int)(last - first).TotalDays + 1;
        if (dayCount > MaxDays)
        {
            throw new ArgumentException($"The backtest range is longer than {MaxDays} days.", nameof(end));
        }

        List<DateTime> dates = Enumerable.Range(0, dayCount).Select(i => DateTime.SpecifyKind(first.AddDays(i), DateTimeKind.Utc)).ToList();
        var notes = new List<string>();
        DefinitionRequirements needs = DefinitionRequirements.For(definition, Resolve);
        foreach (string code in needs.UnresolvedBaseModels)
        {
            notes.Add($"Base model '{code}' is not in the catalogue; its assets are not loaded.");
        }

        var assets = new List<string>(needs.SpotAssets);
        IReadOnlyList<(DateTime AsOf, IReadOnlyList<AssetMarketCap> Ranking)> rankings = [];
        bool approximateRankings = false;
        if (needs.Index is not null)
        {
            (rankings, List<string> indexAssets, approximateRankings) = await IndexHistoryAsync(needs.Index, needs.CashAsset, dates, notes, cancellationToken);
            assets.AddRange(indexAssets.Where(a => !assets.Contains(a, StringComparer.OrdinalIgnoreCase)));
        }

        var closes = new Dictionary<string, decimal?[]>(StringComparer.Ordinal);
        foreach (string asset in assets)
        {
            closes[asset] = await ClosesAsync(asset, dates, notes, cancellationToken);
        }

        closes[needs.CashAsset] = dates.Select(_ => (decimal?)1m).ToArray();
        var funding = new Dictionary<string, decimal?[]>(StringComparer.Ordinal);
        if (definition.Perp is not null)
        {
            IEnumerable<string> fundingAssets = needs.FundingForAllSpotAssets ? assets : needs.FundingAssets;
            foreach (string asset in fundingAssets)
            {
                funding[asset] = await FundingAsync(asset, dates, notes, cancellationToken);
            }
        }

        var volatility = new Dictionary<string, decimal?[]>(StringComparer.Ordinal);
        foreach (string underlying in needs.OptionUnderlyings)
        {
            volatility[underlying] = await VolatilityAsync(underlying, dates, notes, cancellationToken);
        }

        if (needs.OptionUnderlyings.Count > 0)
        {
            notes.Add("Historical option prices are not loaded: options are priced with Black-Scholes on the volatility index (approximate).");
        }

        foreach (string note in notes)
        {
            logger.LogInformation("RIA historical data: {Note}", note);
        }

        return new HistoricalDataset
        {
            Dates = dates,
            Closes = closes,
            FundingAnnualized = funding,
            VolatilityIndex = volatility,
            MarketCaps = rankings,
            MarketCapsAreApproximate = approximateRankings,
            Notes = notes,
        };
    }

    /// <summary>The first day of each reconstitution period within the range, plus the start day.</summary>
    public static List<DateTime> ReconstitutionDates(string? reconstitution, IReadOnlyList<DateTime> dates)
    {
        if (dates.Count == 0)
        {
            return [];
        }

        int months = RebalanceCalendar.Normalize(reconstitution) == RebalanceCalendar.Quarterly ? 3 : 1;
        var result = new List<DateTime> { dates[0] };
        DateTime cursor = new(dates[0].Year, dates[0].Month, 1, 0, 0, 0, DateTimeKind.Utc);
        if (months == 3)
        {
            cursor = new DateTime(cursor.Year, (cursor.Month - 1) / 3 * 3 + 1, 1, 0, 0, 0, DateTimeKind.Utc);
        }

        for (cursor = cursor.AddMonths(months); cursor <= dates[^1]; cursor = cursor.AddMonths(months))
        {
            result.Add(cursor);
        }

        return result;
    }

    private ModelDefinition? Resolve(string code) =>
        catalogue.GetModels().FirstOrDefault(m => string.Equals(m.Code, code, StringComparison.OrdinalIgnoreCase))?.Definition;

    private async Task<(IReadOnlyList<(DateTime, IReadOnlyList<AssetMarketCap>)> Rankings, List<string> Assets, bool Approximate)> IndexHistoryAsync(
        IndexRules rules,
        string cashAsset,
        IReadOnlyList<DateTime> dates,
        List<string> notes,
        CancellationToken cancellationToken
    )
    {
        int depth = Math.Max(1, rules.Count) + Math.Max(0, rules.BufferRanks);
        IReadOnlyList<AssetMarketCap> current;
        try
        {
            current = await marketCaps.GetLatestAsync(LiveMarketSnapshotProvider.RankingSize, cancellationToken);
        }
        catch (MarketDataUnavailableException e)
        {
            notes.Add($"Market caps unavailable ({e.Message}); index rankings are empty.");
            return ([], rules.Include.Select(a => a.ToUpperInvariant()).ToList(), false);
        }

        var categories = current.ToDictionary(c => c.Symbol, c => c.Categories, StringComparer.OrdinalIgnoreCase);
        List<string> candidates = rules.Include.Count > 0
            ? rules.Include.Select(a => a.ToUpperInvariant()).ToList()
            : current.Select(c => c.Symbol).ToList();
        if (rules.Include.Count == 0)
        {
            notes.Add($"Index candidates are today's top {LiveMarketSnapshotProvider.RankingSize} (survivorship bias: assets that dropped out earlier are missing).");
        }

        List<DateTime> reconstitutions = ReconstitutionDates(rules.Reconstitution, dates);
        (IReadOnlyList<(DateTime AsOf, IReadOnlyList<AssetMarketCap> Ranking)>? rankings, string? problem) =
            await marketCaps.GetHistoricalAsync(candidates, categories, reconstitutions, cancellationToken);
        if (rankings is null)
        {
            // The engine needs a ranking on every day: today's ranking stands in for the whole period (approximate, with
            // survivorship bias) instead of failing the run.
            notes.Add($"Historical market caps are unavailable ({problem}); today's ranking was applied to the whole period, "
                + "so the constituents are approximate.");
            List<string> fallback = IndexUniverse.Eligible(rules, current, cashAsset).Take(depth).Select(c => c.Symbol).ToList();
            return ([(dates[0], current)], fallback, true);
        }

        var assets = new List<string>();
        foreach ((DateTime _, IReadOnlyList<AssetMarketCap> ranking) in rankings)
        {
            foreach (AssetMarketCap cap in IndexUniverse.Eligible(rules, ranking, cashAsset).Take(depth))
            {
                if (!assets.Contains(cap.Symbol, StringComparer.OrdinalIgnoreCase))
                {
                    assets.Add(cap.Symbol);
                }
            }
        }

        return (rankings.Select(r => (r.AsOf, r.Ranking)).ToList(), assets, false);
    }

    private async Task<decimal?[]> ClosesAsync(string asset, IReadOnlyList<DateTime> dates, List<string> notes, CancellationToken cancellationToken)
    {
        var values = new decimal?[dates.Count];
        try
        {
            DailySeries? series = await binance.GetDailyRangeAsync(asset, dates[0], dates[^1], cancellationToken);
            if (series is null)
            {
                notes.Add($"{asset}: not listed on Binance against {BinancePublicClient.Quote}; no prices.");
                return values;
            }

            var byDay = series.Days.Zip(series.Closes).ToDictionary(x => x.First.Date, x => x.Second);
            for (int i = 0; i < dates.Count; i++)
            {
                values[i] = byDay.TryGetValue(dates[i], out decimal close) ? close : null;
            }

            int firstIndex = Array.FindIndex(values, v => v is not null);
            if (firstIndex > 0)
            {
                notes.Add($"{asset}: no Binance prices before {Notes.Day(dates[firstIndex])}.");
            }
            else if (firstIndex < 0)
            {
                notes.Add($"{asset}: no Binance prices in the range.");
            }
        }
        catch (MarketDataUnavailableException e)
        {
            notes.Add($"{asset}: prices unavailable ({e.Message}).");
        }

        return values;
    }

    private async Task<decimal?[]> FundingAsync(string asset, IReadOnlyList<DateTime> dates, List<string> notes, CancellationToken cancellationToken)
    {
        var values = new decimal?[dates.Count];
        try
        {
            IReadOnlyList<(DateTime Time, decimal Rate)>? events = await binance.GetFundingAsync(
                asset,
                dates[0],
                dates[^1].AddDays(1).AddMilliseconds(-1),
                cancellationToken
            );
            if (events is null || events.Count == 0)
            {
                notes.Add($"{asset}: no Binance perp funding history.");
                return values;
            }

            var byDay = events.GroupBy(e => e.Time.Date).ToDictionary(g => g.Key, g => g.Sum(e => e.Rate) * 365m);
            for (int i = 0; i < dates.Count; i++)
            {
                values[i] = byDay.TryGetValue(dates[i], out decimal annualised) ? annualised : null;
            }
        }
        catch (MarketDataUnavailableException e)
        {
            notes.Add($"{asset}: funding history unavailable ({e.Message}).");
        }

        return values;
    }

    private async Task<decimal?[]> VolatilityAsync(string underlying, IReadOnlyList<DateTime> dates, List<string> notes, CancellationToken cancellationToken)
    {
        var values = new decimal?[dates.Count];
        try
        {
            IReadOnlyList<(DateTime Day, decimal Value)> dvol = await deribit.GetVolatilityIndexAsync(
                underlying,
                dates[0],
                dates[^1].AddDays(1),
                cancellationToken
            );
            var byDay = dvol.ToDictionary(p => p.Day.Date, p => p.Value);
            for (int i = 0; i < dates.Count; i++)
            {
                values[i] = byDay.TryGetValue(dates[i], out decimal value) ? value : null;
            }

            if (byDay.Count == 0)
            {
                notes.Add($"{underlying}: no Deribit DVOL history in the range.");
            }
        }
        catch (MarketDataUnavailableException e)
        {
            notes.Add($"{underlying}: DVOL history unavailable ({e.Message}).");
        }

        return values;
    }
}
