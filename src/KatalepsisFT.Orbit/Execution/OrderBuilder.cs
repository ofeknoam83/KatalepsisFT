// Copied from Katalepsis Horizen.Ria/Execution/OrderBuilder.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;

namespace KatalepsisFT.Orbit.Execution;

public sealed class OrderBuildInput
{
    public AccountValuation Valuation { get; init; } = new();

    /// <summary>Policy-applied target in account naming (see <see cref="TargetPolicy"/>).</summary>
    public TargetPortfolio Target { get; init; } = new();
    public MarketSnapshot Market { get; init; } = new();
    public decimal MinTradeUsd { get; init; }
    public decimal Band { get; init; }
    public int TwapMinutes { get; init; }

    /// <summary>Estimated cost per trade (fee + half spread) in basis points.</summary>
    public decimal CostBps { get; init; }

    /// <summary>Active linked wallet per role; a role may be missing (always allowed in Paper).</summary>
    public IReadOnlyDictionary<WalletRole, RiaAccountWallet> Wallets { get; init; } = new Dictionary<WalletRole, RiaAccountWallet>();
}

public sealed class OrderBuildResult
{
    public List<RiaProposalOrder> Orders { get; init; } = new();

    /// <summary>Spot weight per asset (account cash included) after every order fills.</summary>
    public Dictionary<string, decimal> WeightsAfter { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, decimal> SpotQuantitiesAfter { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, decimal> PerpQuantitiesAfter { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, decimal> OptionQuantitiesAfter { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public decimal CashAfterUsd { get; set; }
    public decimal NavAfterUsd { get; set; }
    public decimal EstimatedCostUsd { get; set; }

    /// <summary>Targeted or held assets without a price: no order could be built for them.</summary>
    public List<string> MissingPrices { get; init; } = new();

    /// <summary>Assets still outside the band after the orders by at least the minimum trade size.</summary>
    public List<string> BandBreaches { get; init; } = new();

    /// <summary>Uncovered short option exposure after the orders (sold calls vs spot, sold puts vs cash).</summary>
    public List<string> UncoveredShortOptions { get; init; } = new();

    public decimal EstimatedCostBps =>
        Orders.Sum(o => o.NotionalUsd) is decimal total && total > 0 ? Math.Round(EstimatedCostUsd / total * 10_000m, 2) : 0m;
}

/// <summary>
/// Turns current holdings and a target into parent orders (pure): spot sells, then spot buys, then perps
/// (reductions first), then option legs (closes and rolls before opens).
/// </summary>
public static class OrderBuilder
{
    public const int QuantityDecimals = 8;
    public const string PerpQuoteAsset = "USDT";

    public static string LegInstrumentName(OptionLegTarget leg) =>
        !string.IsNullOrWhiteSpace(leg.InstrumentName)
            ? leg.InstrumentName.Trim().ToUpperInvariant()
            : OptionInstrumentNames.Format(leg.Underlying, leg.Expiry, leg.Strike, leg.Right);

    public static OrderBuildResult Build(OrderBuildInput input)
    {
        AccountValuation v = input.Valuation;
        string cash = v.CashAsset;
        decimal nav = v.NavUsd;
        decimal costRate = input.CostBps / 10_000m;
        var result = new OrderBuildResult();
        result.MissingPrices.AddRange(v.MissingPrices);

        foreach ((string asset, decimal qty) in v.SpotQuantities)
        {
            result.SpotQuantitiesAfter[asset] = qty;
        }

        foreach ((string asset, decimal qty) in v.PerpQuantities)
        {
            result.PerpQuantitiesAfter[asset] = qty;
        }

        foreach ((string name, decimal qty) in v.OptionQuantities)
        {
            result.OptionQuantitiesAfter[name] = qty;
        }

        decimal cashAfter = v.CashUsd;
        decimal costUsd = 0m;

        // ---- Spot ----
        var sells = new List<RiaProposalOrder>();
        var buys = new List<RiaProposalOrder>();
        var buyPrices = new Dictionary<RiaProposalOrder, (string Asset, decimal Current)>();
        IEnumerable<string> spotAssets = input
            .Target.SpotWeights.Keys.Concat(v.SpotQuantities.Keys)
            .Select(RiaAssets.Normalize)
            .Where(a => a != cash)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(a => a, StringComparer.Ordinal);
        foreach (string asset in spotAssets)
        {
            decimal targetWeight = Weight(input.Target.SpotWeights, asset);
            decimal current = v.SpotQuantities.GetValueOrDefault(asset);
            decimal? price = RiaAssets.PriceUsd(input.Market.Prices, asset) ?? (v.Prices.TryGetValue(asset, out decimal p) ? p : null);
            if (price is null)
            {
                if ((targetWeight > 0 || current != 0) && !result.MissingPrices.Contains(asset))
                {
                    result.MissingPrices.Add(asset);
                }

                continue;
            }

            decimal delta = targetWeight <= 0 ? -current : targetWeight * nav / price.Value - current;
            decimal quantity = targetWeight <= 0 ? Truncate(current, 10) : Truncate(Math.Abs(delta), QuantityDecimals);
            if (delta == 0 || quantity <= 0)
            {
                continue;
            }

            decimal notional = quantity * price.Value;
            if (notional < input.MinTradeUsd)
            {
                continue;
            }

            RiaOrderSide side = delta > 0 ? RiaOrderSide.Buy : RiaOrderSide.Sell;
            RiaProposalOrder order = NewOrder(input, InstrumentType.Spot, WalletRole.Spot, $"{asset}/{cash}", asset, cash, side, quantity, price.Value);
            if (side == RiaOrderSide.Sell)
            {
                sells.Add(order);
                result.SpotQuantitiesAfter[asset] = current - quantity;
                cashAfter += notional;
                costUsd += notional * costRate;
            }
            else
            {
                buys.Add(order);
                buyPrices[order] = (asset, current);
            }
        }

        // Buys are paid from the cash left after the sells. A fully invested target (no cash weight) would otherwise
        // overspend by the trading costs, so buys are scaled down proportionally to what the cash can pay.
        decimal buyNotional = buys.Sum(o => o.Quantity * o.ReferencePrice);
        decimal spendable = Math.Max(0m, cashAfter - costUsd);
        decimal scale = buyNotional <= 0 ? 1m : Math.Min(1m, spendable / (buyNotional * (1m + costRate)));
        foreach (RiaProposalOrder buy in buys.ToList())
        {
            (string asset, decimal current) = buyPrices[buy];
            if (scale < 1m)
            {
                buy.Quantity = Truncate(buy.Quantity * scale, QuantityDecimals);
                buy.NotionalUsd = Math.Round(buy.Quantity * buy.ReferencePrice, 2);
                if (buy.Quantity <= 0 || buy.Quantity * buy.ReferencePrice < input.MinTradeUsd)
                {
                    buys.Remove(buy);
                    continue;
                }
            }

            decimal notional = buy.Quantity * buy.ReferencePrice;
            result.SpotQuantitiesAfter[asset] = current + buy.Quantity;
            cashAfter -= notional;
            costUsd += notional * costRate;
        }

        // ---- Perps ----
        var perpOrders = new List<(RiaProposalOrder Order, bool Reduces)>();
        IEnumerable<string> perpAssets = input
            .Target.PerpWeights.Keys.Concat(v.PerpQuantities.Keys)
            .Select(RiaAssets.Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(a => a, StringComparer.Ordinal);
        foreach (string asset in perpAssets)
        {
            decimal targetWeight = Weight(input.Target.PerpWeights, asset);
            decimal current = v.PerpQuantities.GetValueOrDefault(asset);
            decimal? price = RiaAssets.PriceUsd(input.Market.Prices, asset);
            if (price is null)
            {
                if ((targetWeight != 0 || current != 0) && !result.MissingPrices.Contains($"{asset}-PERP"))
                {
                    result.MissingPrices.Add($"{asset}-PERP");
                }

                continue;
            }

            decimal targetQuantity = targetWeight == 0 ? 0m : targetWeight * nav / price.Value;
            decimal delta = targetQuantity - current;
            decimal quantity = targetWeight == 0 ? Truncate(Math.Abs(current), 10) : Truncate(Math.Abs(delta), QuantityDecimals);
            if (delta == 0 || quantity <= 0 || quantity * price.Value < input.MinTradeUsd)
            {
                continue;
            }

            RiaOrderSide side = delta > 0 ? RiaOrderSide.Buy : RiaOrderSide.Sell;
            bool reduces = current != 0 && Math.Sign(delta) != Math.Sign(current) && Math.Abs(targetQuantity) < Math.Abs(current)
                && (targetQuantity == 0 || Math.Sign(targetQuantity) == Math.Sign(current));
            RiaProposalOrder order = NewOrder(input, InstrumentType.Perp, WalletRole.Perp, $"{asset}-PERP", asset, PerpQuoteAsset, side, quantity, price.Value);
            order.Leverage = 1;
            order.ReduceOnly = reduces;
            perpOrders.Add((order, reduces));
            result.PerpQuantitiesAfter[asset] = current + (side == RiaOrderSide.Buy ? quantity : -quantity);
            costUsd += quantity * price.Value * costRate;
        }

        // ---- Options ----
        var targetLegs = new Dictionary<string, (decimal Quantity, OptionLegTarget Leg)>(StringComparer.OrdinalIgnoreCase);
        foreach (OptionLegTarget leg in input.Target.OptionLegs)
        {
            string name = LegInstrumentName(leg);
            decimal existing = targetLegs.TryGetValue(name, out var t) ? t.Quantity : 0m;
            targetLegs[name] = (existing + leg.Quantity, leg);
        }

        var optionOrders = new List<(RiaProposalOrder Order, bool Closes)>();
        IEnumerable<string> names = targetLegs.Keys.Concat(v.OptionQuantities.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.Ordinal);
        foreach (string name in names)
        {
            decimal target = targetLegs.TryGetValue(name, out var t) ? t.Quantity : 0m;
            decimal current = v.OptionQuantities.GetValueOrDefault(name);
            decimal delta = Truncate(target - current, QuantityDecimals);
            if (delta == 0)
            {
                continue;
            }

            OptionInstrumentNames.Parsed? parsed = OptionInstrumentNames.TryParse(name);
            OptionLegTarget? leg = targetLegs.TryGetValue(name, out var tl) ? tl.Leg : null;
            string underlying = RiaAssets.Normalize(leg?.Underlying ?? parsed?.Underlying ?? string.Empty);
            decimal underlyingPrice = RiaAssets.PriceUsd(input.Market.Prices, underlying) ?? 0m;
            decimal quantity = Math.Abs(delta);
            if (underlyingPrice > 0 && quantity * underlyingPrice < input.MinTradeUsd)
            {
                continue;
            }

            OptionQuote? quote = AccountValuator.FindOption(input.Market, name);
            bool closes = current != 0 && Math.Sign(delta) != Math.Sign(current) && Math.Abs(target) <= Math.Abs(current);
            if (quote is null && !result.MissingPrices.Contains(name))
            {
                result.MissingPrices.Add(name);
            }

            decimal mark = quote?.MarkPriceUsd ?? 0m;
            RiaOrderSide side = delta > 0 ? RiaOrderSide.Buy : RiaOrderSide.Sell;
            RiaProposalOrder order = NewOrder(
                input,
                InstrumentType.Option,
                WalletRole.Options,
                name,
                underlying,
                parsed?.SettlementAsset ?? underlying,
                side,
                quantity,
                mark
            );
            order.OptionRight = leg?.Right ?? parsed?.Right;
            order.Strike = leg?.Strike ?? parsed?.Strike;
            order.Expiry = leg?.Expiry ?? parsed?.Expiry;
            order.ReduceOnly = closes;
            optionOrders.Add((order, closes));
            result.OptionQuantitiesAfter[name] = current + delta;
            cashAfter += side == RiaOrderSide.Sell ? quantity * mark : -quantity * mark;
            costUsd += quantity * mark * costRate;
        }

        // ---- Sequence ----
        int sequence = 0;
        IEnumerable<RiaProposalOrder> ordered = sells
            .OrderByDescending(o => o.NotionalUsd)
            .Concat(buys.OrderByDescending(o => o.NotionalUsd))
            .Concat(perpOrders.OrderByDescending(p => p.Reduces).ThenByDescending(p => p.Order.NotionalUsd).Select(p => p.Order))
            .Concat(optionOrders.OrderByDescending(p => p.Closes).ThenByDescending(p => p.Order.NotionalUsd).Select(p => p.Order));
        foreach (RiaProposalOrder order in ordered)
        {
            order.Sequence = ++sequence;
            result.Orders.Add(order);
        }

        cashAfter -= costUsd;
        result.SpotQuantitiesAfter[cash] = cashAfter / (v.Prices.TryGetValue(cash, out decimal cashPrice) && cashPrice > 0 ? cashPrice : 1m);
        result.CashAfterUsd = cashAfter;
        result.EstimatedCostUsd = costUsd;

        decimal navAfter = nav - costUsd;
        result.NavAfterUsd = navAfter;
        foreach ((string asset, decimal qty) in result.SpotQuantitiesAfter)
        {
            decimal price = asset == cash ? 1m : RiaAssets.PriceUsd(input.Market.Prices, asset) ?? v.Prices.GetValueOrDefault(asset);
            decimal value = asset == cash ? cashAfter : qty * price;
            if (value == 0 && Weight(input.Target.SpotWeights, asset) == 0)
            {
                continue;
            }

            result.WeightsAfter[asset] = navAfter > 0 ? Math.Round(value / navAfter, 6) : 0m;
        }

        foreach ((string asset, decimal weight) in input.Target.SpotWeights)
        {
            string key = RiaAssets.Normalize(asset);
            result.WeightsAfter.TryAdd(key, 0m);
        }

        foreach ((string asset, decimal after) in result.WeightsAfter)
        {
            decimal residual = Math.Abs(after - Weight(input.Target.SpotWeights, asset));
            if (residual > input.Band + 0.000001m && residual * nav >= input.MinTradeUsd)
            {
                result.BandBreaches.Add(asset);
            }
        }

        // Sold calls must be covered by spot of the underlying, sold puts by cash (strike × quantity).
        decimal shortPutCash = 0m;
        foreach (IGrouping<string, KeyValuePair<string, decimal>> group in result
            .OptionQuantitiesAfter.Where(x => x.Value < 0)
            .GroupBy(x => OptionInstrumentNames.TryParse(x.Key)?.Underlying ?? x.Key))
        {
            decimal shortCalls = 0m;
            foreach ((string name, decimal qty) in group)
            {
                OptionInstrumentNames.Parsed? parsed = OptionInstrumentNames.TryParse(name);
                OptionRight? right = parsed?.Right ?? input.Target.OptionLegs.FirstOrDefault(l => LegInstrumentName(l) == name)?.Right;
                decimal strike = parsed?.Strike ?? input.Target.OptionLegs.FirstOrDefault(l => LegInstrumentName(l) == name)?.Strike ?? 0m;
                if (right == OptionRight.Call)
                {
                    shortCalls += -qty;
                }
                else
                {
                    shortPutCash += -qty * strike;
                }
            }

            decimal spotAfter = result.SpotQuantitiesAfter.GetValueOrDefault(group.Key);
            if (shortCalls > spotAfter + 0.00000001m)
            {
                result.UncoveredShortOptions.Add($"sold calls on {group.Key}: {shortCalls:0.########} vs spot {spotAfter:0.########}");
            }
        }

        if (shortPutCash > Math.Max(0m, cashAfter) + 0.01m)
        {
            result.UncoveredShortOptions.Add($"sold puts need {shortPutCash:0.00} USD of cash, {Math.Max(0m, cashAfter):0.00} available");
        }

        return result;
    }

    private static RiaProposalOrder NewOrder(
        OrderBuildInput input,
        InstrumentType instrument,
        WalletRole role,
        string symbol,
        string baseAsset,
        string quoteAsset,
        RiaOrderSide side,
        decimal quantity,
        decimal price
    )
    {
        input.Wallets.TryGetValue(role, out RiaAccountWallet? wallet);
        return new RiaProposalOrder
        {
            Instrument = instrument,
            MarketCode = wallet?.MarketCode,
            WalletId = wallet?.WalletId,
            Symbol = symbol,
            BaseAsset = baseAsset,
            QuoteAsset = quoteAsset,
            Side = side,
            Quantity = quantity,
            ReferencePrice = price,
            NotionalUsd = Math.Round(quantity * price, 2),
            Style = ExecutionStyle.Twap,
            TwapMinutes = input.TwapMinutes,
            Status = RiaOrderStatus.Pending,
        };
    }

    private static decimal Weight(IReadOnlyDictionary<string, decimal> weights, string asset)
    {
        foreach ((string key, decimal value) in weights)
        {
            if (string.Equals(key, asset, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return 0m;
    }

    public static decimal Truncate(decimal value, int decimals) => Math.Round(value, decimals, MidpointRounding.ToZero);
}
