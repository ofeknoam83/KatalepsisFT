// Copied from Katalepsis Horizen.Ria/Execution/AccountValuation.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>Holdings of one account valued in USD at snapshot prices. Keys are upper-case tickers (instrument names for options).</summary>
public sealed class AccountValuation
{
    public decimal NavUsd { get; set; }

    /// <summary>The account's cash asset (e.g. USDT); its quantity is in <see cref="SpotQuantities"/>.</summary>
    public string CashAsset { get; init; } = "USDC";
    public Dictionary<string, decimal> SpotQuantities { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, decimal> PerpQuantities { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, decimal> OptionQuantities { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>USD price used per asset (spot / perp underlying) or option instrument.</summary>
    public Dictionary<string, decimal> Prices { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Assets or instruments that are held but have no price; they are valued at 0.</summary>
    public List<string> MissingPrices { get; init; } = new();
    public List<HoldingLine> Lines { get; init; } = new();

    public decimal SpotValueUsd(string asset) =>
        SpotQuantities.TryGetValue(asset, out decimal q) && Prices.TryGetValue(asset, out decimal p) ? q * p : 0m;

    public decimal CashUsd => SpotValueUsd(CashAsset);
}

/// <summary>Values holdings (spot + perp unrealised PnL + option marks) and builds <see cref="HoldingLine"/>s (design §6).</summary>
public static class AccountValuator
{
    public static AccountValuation Value(
        VenueHoldings holdings,
        MarketSnapshot market,
        string cashAsset,
        IReadOnlyDictionary<string, decimal> perpEntryPrices
    )
    {
        string cash = RiaAssets.Normalize(cashAsset);
        var valuation = new AccountValuation { CashAsset = cash };
        Merge(valuation.SpotQuantities, holdings.SpotQuantities);
        Merge(valuation.PerpQuantities, holdings.PerpQuantities);
        Merge(valuation.OptionQuantities, holdings.OptionQuantities);
        if (!valuation.SpotQuantities.ContainsKey(cash))
        {
            valuation.SpotQuantities[cash] = 0m;
        }

        var lines = new List<HoldingLine>();
        decimal nav = 0m;

        foreach ((string asset, decimal quantity) in valuation.SpotQuantities.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            decimal? price = RiaAssets.PriceUsd(market.Prices, asset);
            if (price is null)
            {
                if (quantity != 0)
                {
                    valuation.MissingPrices.Add(asset);
                }

                continue;
            }

            valuation.Prices[asset] = price.Value;
            decimal value = quantity * price.Value;
            nav += value;
            lines.Add(
                new HoldingLine
                {
                    Asset = asset,
                    Instrument = nameof(InstrumentType.Spot),
                    Symbol = asset,
                    Quantity = quantity,
                    PriceUsd = price.Value,
                    ValueUsd = value,
                }
            );
        }

        foreach ((string asset, decimal quantity) in valuation.PerpQuantities.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (quantity == 0)
            {
                continue;
            }

            decimal? price = RiaAssets.PriceUsd(market.Prices, asset);
            if (price is null)
            {
                valuation.MissingPrices.Add($"{asset}-PERP");
                continue;
            }

            valuation.Prices[asset] = price.Value;
            decimal entry = perpEntryPrices.TryGetValue(asset, out decimal e) && e > 0 ? e : price.Value;
            nav += quantity * (price.Value - entry);
            lines.Add(
                new HoldingLine
                {
                    Asset = asset,
                    Instrument = nameof(InstrumentType.Perp),
                    Symbol = asset,
                    Quantity = quantity,
                    PriceUsd = price.Value,
                    ValueUsd = quantity * price.Value,
                }
            );
        }

        foreach ((string name, decimal quantity) in valuation.OptionQuantities.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (quantity == 0)
            {
                continue;
            }

            OptionQuote? quote = FindOption(market, name);
            OptionInstrumentNames.Parsed? parsed = OptionInstrumentNames.TryParse(name);
            if (quote is null)
            {
                valuation.MissingPrices.Add(name);
                continue;
            }

            valuation.Prices[name] = quote.MarkPriceUsd;
            decimal value = quantity * quote.MarkPriceUsd;
            nav += value;
            lines.Add(
                new HoldingLine
                {
                    Asset = parsed?.Underlying ?? quote.Underlying,
                    Instrument = nameof(InstrumentType.Option),
                    Symbol = name,
                    Quantity = quantity,
                    PriceUsd = quote.MarkPriceUsd,
                    ValueUsd = value,
                }
            );
        }

        foreach (HoldingLine line in lines)
        {
            line.Weight = nav > 0 ? Math.Round(line.ValueUsd / nav, 8) : 0m;
        }

        valuation.Lines.AddRange(lines);
        valuation.NavUsd = nav;
        return valuation;
    }

    /// <summary>
    /// Sets <see cref="HoldingLine.TargetWeight"/> on every line and adds zero-quantity lines for targeted assets
    /// that are not held, so drift (weight − targetWeight) covers the whole model.
    /// </summary>
    public static void ApplyTargets(AccountValuation valuation, TargetPortfolio target, MarketSnapshot market)
    {
        foreach (HoldingLine line in valuation.Lines)
        {
            line.TargetWeight = line.Instrument switch
            {
                nameof(InstrumentType.Spot) => Lookup(target.SpotWeights, line.Asset),
                nameof(InstrumentType.Perp) => Lookup(target.PerpWeights, line.Asset),
                _ => OptionTargetWeight(target, line.Symbol, line.PriceUsd, valuation.NavUsd),
            };
        }

        foreach ((string asset, decimal weight) in target.SpotWeights)
        {
            if (weight == 0 || valuation.Lines.Any(l => l.Instrument == nameof(InstrumentType.Spot) && Same(l.Asset, asset)))
            {
                continue;
            }

            decimal price = RiaAssets.PriceUsd(market.Prices, asset) ?? 0m;
            valuation.Lines.Add(
                new HoldingLine
                {
                    Asset = RiaAssets.Normalize(asset),
                    Instrument = nameof(InstrumentType.Spot),
                    Symbol = RiaAssets.Normalize(asset),
                    PriceUsd = price,
                    TargetWeight = weight,
                }
            );
        }

        foreach ((string asset, decimal weight) in target.PerpWeights)
        {
            if (weight == 0 || valuation.Lines.Any(l => l.Instrument == nameof(InstrumentType.Perp) && Same(l.Asset, asset)))
            {
                continue;
            }

            valuation.Lines.Add(
                new HoldingLine
                {
                    Asset = RiaAssets.Normalize(asset),
                    Instrument = nameof(InstrumentType.Perp),
                    Symbol = RiaAssets.Normalize(asset),
                    PriceUsd = RiaAssets.PriceUsd(market.Prices, asset) ?? 0m,
                    TargetWeight = weight,
                }
            );
        }
    }

    /// <summary>Current weights in the model's naming (the account cash asset is reported as the model cash asset).</summary>
    public static Dictionary<string, decimal> SpotWeightsForModel(AccountValuation valuation, string modelCashAsset)
    {
        var weights = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (valuation.NavUsd <= 0)
        {
            return weights;
        }

        foreach ((string asset, decimal quantity) in valuation.SpotQuantities)
        {
            if (!valuation.Prices.TryGetValue(asset, out decimal price))
            {
                continue;
            }

            string key = Same(asset, valuation.CashAsset) ? RiaAssets.Normalize(modelCashAsset) : asset;
            weights[key] = weights.GetValueOrDefault(key) + quantity * price / valuation.NavUsd;
        }

        return weights;
    }

    public static OptionQuote? FindOption(MarketSnapshot market, string instrumentName) =>
        market.OptionChain.FirstOrDefault(q => string.Equals(q.InstrumentName, instrumentName, StringComparison.OrdinalIgnoreCase));

    private static decimal OptionTargetWeight(TargetPortfolio target, string name, decimal mark, decimal nav)
    {
        decimal quantity = target
            .OptionLegs.Where(l => string.Equals(OrderBuilder.LegInstrumentName(l), name, StringComparison.OrdinalIgnoreCase))
            .Sum(l => l.Quantity);
        return nav > 0 ? Math.Round(quantity * mark / nav, 8) : 0m;
    }

    private static decimal Lookup(IReadOnlyDictionary<string, decimal> weights, string asset) =>
        weights.FirstOrDefault(x => Same(x.Key, asset)).Value;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void Merge(Dictionary<string, decimal> into, IReadOnlyDictionary<string, decimal> from)
    {
        foreach ((string key, decimal quantity) in from)
        {
            string k = key.Contains('-') ? key.Trim().ToUpperInvariant() : RiaAssets.Normalize(key);
            into[k] = into.GetValueOrDefault(k) + quantity;
        }
    }
}
