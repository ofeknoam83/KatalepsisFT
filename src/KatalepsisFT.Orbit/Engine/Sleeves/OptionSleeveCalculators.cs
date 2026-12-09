// Copied from Katalepsis Horizen.Ria/Engine/Sleeves/OptionSleeveCalculators.cs at commit 9847e4f.
using System.Globalization;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine.Common;

namespace KatalepsisFT.Orbit.Engine.Sleeves;

/// <summary>Known option sleeve strategies. The calculator key is "option:" + strategy.</summary>
public static class OptionStrategies
{
    public const string Prefix = "option:";
    public const string CoveredCall = "covered_call";
    public const string Collar = "collar";
    public const string Buffer = "buffer";
    public const string CashSecuredPut = "cash_secured_put";
    public const string TailHedge = "tail_hedge";
}

/// <summary>
/// Base of the option sleeves. Legs are in underlying units: coverage × spot quantity (NAV × weight / price), or
/// cash / strike for cash-secured puts. Existing legs are kept until RollDaysBeforeExpiry, then the structure rolls to
/// the expiry closest to TenorDays. Only long options, covered calls, cash-secured puts and put spreads are produced.
/// </summary>
public abstract class OptionSleeveCalculatorBase : SleeveCalculatorBase
{
    /// <summary>Option quantities are truncated (never rounded up) to this many decimals so cover is never exceeded.</summary>
    public const int QuantityDecimals = 8;

    protected abstract string Strategy { get; }

    public override string Key => OptionStrategies.Prefix + Strategy;

    public override void Apply(ModelDefinition definition, MarketSnapshot market, AccountState account, TargetPortfolio target)
    {
        OptionSleeve sleeve = definition.Options ?? new OptionSleeve { Strategy = Strategy };
        var context = new OptionContext(definition, sleeve, market, account, target);
        target.Explanation["option_strategy"] = Strategy;
        target.Explanation["option_underlying"] = context.Underlying;
        target.Explanation["option_spot"] = Fmt.Usd(context.Spot);
        if (account.NavUsd <= 0m)
        {
            target.Explanation["option_note"] = "Account NAV unknown: legs are shown with quantity 0.";
        }

        Build(context);
        int index = 1;
        foreach (OptionLegTarget leg in target.OptionLegs.Where(l => OptionChainTools.SameAsset(l.Underlying, context.Underlying)))
        {
            string side = leg.Quantity < 0m ? "sell" : "buy";
            target.Explanation[$"option_leg_{index++}"] =
                $"{side} {Fmt.Num(Math.Abs(leg.Quantity), 6)} {leg.InstrumentName} ({leg.Purpose})";
        }
    }

    protected abstract void Build(OptionContext context);

    /// <summary>Planned legs of a structure, matched against existing positions by right and sign.</summary>
    protected sealed record LegShape(OptionRight Right, int Sign);

    /// <summary>Everything a strategy needs for one evaluation.</summary>
    protected sealed class OptionContext
    {
        public OptionContext(ModelDefinition definition, OptionSleeve sleeve, MarketSnapshot market, AccountState account, TargetPortfolio target)
        {
            Definition = definition;
            Sleeve = sleeve;
            Market = market;
            Account = account;
            Target = target;
            Underlying = sleeve.Underlying.ToUpperInvariant();
            Spot = MarketView.Price(market, Underlying, definition.CashAsset);
            Coverage = Math.Clamp(sleeve.Coverage, 0m, 1m);
            decimal underlyingWeight = target.SpotWeights.Where(kv => OptionChainTools.SameAsset(kv.Key, Underlying)).Sum(kv => kv.Value);
            decimal cashWeight = target.SpotWeights.Where(kv => CashAssets.IsCash(kv.Key, definition.CashAsset)).Sum(kv => kv.Value);
            Nav = Math.Max(0m, account.NavUsd);
            SpotQuantity = Spot > 0m ? Nav * underlyingWeight / Spot : 0m;
            CashUsd = Nav * cashWeight;
            HasUnderlying = underlyingWeight > 0m;
        }

        public ModelDefinition Definition { get; }
        public OptionSleeve Sleeve { get; }
        public MarketSnapshot Market { get; }
        public AccountState Account { get; }
        public TargetPortfolio Target { get; }
        public string Underlying { get; }
        public decimal Spot { get; }
        public decimal Coverage { get; }
        public decimal Nav { get; }

        /// <summary>Underlying units held at target (NAV × weight / price).</summary>
        public decimal SpotQuantity { get; }

        /// <summary>USD held in the cash sleeve at target.</summary>
        public decimal CashUsd { get; }
        public bool HasUnderlying { get; }

        public Dictionary<string, string> Explanation => Target.Explanation;

        /// <summary>
        /// Existing positions matching every planned leg (same underlying, right and sign) that are still outside the roll
        /// window; null when the structure must be (re)opened.
        /// </summary>
        public List<OptionPositionState>? KeepExisting(IReadOnlyList<LegShape> shapes)
        {
            DateTime rollFrom = Market.AsOf.AddDays(Math.Max(0, Sleeve.RollDaysBeforeExpiry));
            var available = Account
                .Options.Where(o => OptionChainTools.SameAsset(o.Underlying, Underlying) && o.Quantity != 0m)
                .OrderBy(o => o.Expiry)
                .ThenBy(o => o.Strike)
                .ToList();
            var matches = new List<OptionPositionState>();
            foreach (LegShape shape in shapes)
            {
                OptionPositionState? match = available.FirstOrDefault(o =>
                    o.Right == shape.Right && Math.Sign(o.Quantity) == shape.Sign && !matches.Contains(o)
                );
                if (match is null)
                {
                    Explanation["option_roll"] = available.Count == 0 ? "open new structure" : "existing legs do not match: reopen";
                    return null;
                }

                if (match.Expiry <= rollFrom)
                {
                    Explanation["option_roll"] =
                        $"roll: {match.InstrumentName} expires {match.Expiry:yyyy-MM-dd}, within {Sleeve.RollDaysBeforeExpiry} days";
                    return null;
                }

                matches.Add(match);
            }

            double days = (matches.Min(m => m.Expiry) - Market.AsOf).TotalDays;
            Explanation["option_roll"] = $"hold existing legs ({days.ToString("F0", CultureInfo.InvariantCulture)} days to expiry)";
            Explanation["option_expiry"] = matches[0].Expiry.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
            return matches;
        }

        public DateTime NewExpiry()
        {
            (DateTime expiry, bool synthetic) = OptionChainTools.SelectExpiry(
                Market.OptionChain,
                Underlying,
                Market.AsOf,
                Sleeve.TenorDays,
                Sleeve.RollDaysBeforeExpiry
            );
            Explanation["option_expiry"] = expiry.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
            Explanation["option_expiry_source"] = synthetic ? "synthetic (no chain)" : "chain";
            return expiry;
        }

        public decimal NewStrike(OptionRight right, DateTime expiry, decimal moneyness, decimal? delta, string label)
        {
            (decimal strike, string method) = OptionChainTools.SelectStrike(Market.OptionChain, Underlying, right, expiry, Spot, moneyness, delta);
            Explanation[$"option_{label}_strike"] = $"{Fmt.Usd(strike)} ({method})";
            return strike;
        }

        public decimal Premium(OptionRight right, decimal strike, DateTime expiry) =>
            OptionChainTools.Premium(Market, Underlying, right, strike, expiry, Spot, out _);

        public void AddLeg(OptionRight right, decimal strike, DateTime expiry, decimal signedQuantity, string purpose, string? existingName = null)
        {
            decimal quantity = Math.Round(signedQuantity, QuantityDecimals, MidpointRounding.ToZero);
            string name =
                existingName
                ?? OptionChainTools.FindQuote(Market.OptionChain, Underlying, right, strike, expiry)?.InstrumentName
                ?? OptionChainTools.InstrumentName(Underlying, expiry, strike, right);
            Target.OptionLegs.Add(new OptionLegTarget(Underlying, right, strike, expiry, quantity, name, purpose));
        }

        /// <summary>Coverage × spot quantity; false (with an explanation) when there is no spot position to cover.</summary>
        public bool TryCoveredQuantity(out decimal quantity)
        {
            quantity = Coverage * SpotQuantity;
            if (!HasUnderlying)
            {
                Explanation["option_note"] = $"No {Underlying} spot target: no options (sold calls must be covered).";
                return false;
            }

            return true;
        }
    }
}

/// <summary>"option:covered_call": sell calls on coverage × the spot position.</summary>
public sealed class CoveredCallCalculator : OptionSleeveCalculatorBase
{
    protected override string Strategy => OptionStrategies.CoveredCall;

    protected override void Build(OptionContext c)
    {
        if (!c.TryCoveredQuantity(out decimal quantity))
        {
            return;
        }

        List<OptionPositionState>? kept = c.KeepExisting([new LegShape(OptionRight.Call, -1)]);
        if (kept is not null)
        {
            c.AddLeg(OptionRight.Call, kept[0].Strike, kept[0].Expiry, -quantity, "covered_call", kept[0].InstrumentName);
            return;
        }

        DateTime expiry = c.NewExpiry();
        decimal strike = c.NewStrike(OptionRight.Call, expiry, c.Sleeve.CallMoneyness ?? 1.10m, c.Sleeve.CallDelta, "call");
        c.AddLeg(OptionRight.Call, strike, expiry, -quantity, "covered_call");
    }
}

/// <summary>"option:collar": buy a put and sell a call on coverage × the spot position.</summary>
public sealed class CollarCalculator : OptionSleeveCalculatorBase
{
    protected override string Strategy => OptionStrategies.Collar;

    protected override void Build(OptionContext c)
    {
        if (!c.TryCoveredQuantity(out decimal quantity))
        {
            return;
        }

        List<OptionPositionState>? kept = c.KeepExisting([new LegShape(OptionRight.Put, 1), new LegShape(OptionRight.Call, -1)]);
        if (kept is not null)
        {
            c.AddLeg(OptionRight.Put, kept[0].Strike, kept[0].Expiry, quantity, "collar_put", kept[0].InstrumentName);
            c.AddLeg(OptionRight.Call, kept[1].Strike, kept[1].Expiry, -quantity, "collar_call", kept[1].InstrumentName);
            return;
        }

        DateTime expiry = c.NewExpiry();
        decimal put = c.NewStrike(OptionRight.Put, expiry, c.Sleeve.PutMoneyness ?? 0.80m, c.Sleeve.PutDelta, "put");
        decimal call = c.NewStrike(OptionRight.Call, expiry, c.Sleeve.CallMoneyness ?? 1.20m, c.Sleeve.CallDelta, "call");
        c.AddLeg(OptionRight.Put, put, expiry, quantity, "collar_put");
        c.AddLeg(OptionRight.Call, call, expiry, -quantity, "collar_call");
        decimal net = c.Premium(OptionRight.Call, call, expiry) - c.Premium(OptionRight.Put, put, expiry);
        c.Explanation["option_net_premium"] = $"{Fmt.Usd(net)} per {c.Underlying} (credit > 0)";
    }
}

/// <summary>
/// "option:buffer": long put at ~spot, short put at the floor (a put spread that absorbs the first losses), and a short
/// call whose premium pays for the spread (strike chosen so the net premium is closest to zero). Marks from the chain,
/// Black-Scholes on the volatility index otherwise.
/// </summary>
public sealed class BufferCalculator : OptionSleeveCalculatorBase
{
    protected override string Strategy => OptionStrategies.Buffer;

    protected override void Build(OptionContext c)
    {
        if (!c.TryCoveredQuantity(out decimal quantity))
        {
            return;
        }

        List<OptionPositionState>? kept = c.KeepExisting(
            [new LegShape(OptionRight.Put, 1), new LegShape(OptionRight.Put, -1), new LegShape(OptionRight.Call, -1)]
        );
        if (kept is not null && kept[0].Strike > kept[1].Strike && kept[0].Expiry == kept[1].Expiry)
        {
            c.AddLeg(OptionRight.Put, kept[0].Strike, kept[0].Expiry, quantity, "buffer_long_put", kept[0].InstrumentName);
            c.AddLeg(OptionRight.Put, kept[1].Strike, kept[1].Expiry, -quantity, "buffer_short_put", kept[1].InstrumentName);
            c.AddLeg(OptionRight.Call, kept[2].Strike, kept[2].Expiry, -quantity, "buffer_cap_call", kept[2].InstrumentName);
            return;
        }

        DateTime expiry = c.NewExpiry();
        decimal longPut = c.NewStrike(OptionRight.Put, expiry, c.Sleeve.PutMoneyness ?? 1.00m, c.Sleeve.PutDelta, "long_put");
        decimal floor = c.NewStrike(OptionRight.Put, expiry, c.Sleeve.BufferFloorMoneyness ?? 0.85m, null, "short_put");
        if (floor >= longPut)
        {
            floor = longPut - OptionChainTools.StrikeIncrement(c.Underlying, longPut);
            c.Explanation["option_short_put_strike"] = $"{Fmt.Usd(floor)} (one increment below the long put)";
        }

        decimal debit = c.Premium(OptionRight.Put, longPut, expiry) - c.Premium(OptionRight.Put, floor, expiry);
        (decimal call, decimal callPremium) = BalancingCall(c, expiry, debit);
        c.Explanation["option_cap_call_strike"] = $"{Fmt.Usd(call)} (premium balance)";
        c.Explanation["option_put_spread_debit"] = $"{Fmt.Usd(debit)} per {c.Underlying}";
        c.Explanation["option_net_premium"] = $"{Fmt.Usd(callPremium - debit)} per {c.Underlying} (credit > 0)";
        c.AddLeg(OptionRight.Put, longPut, expiry, quantity, "buffer_long_put");
        c.AddLeg(OptionRight.Put, floor, expiry, -quantity, "buffer_short_put");
        c.AddLeg(OptionRight.Call, call, expiry, -quantity, "buffer_cap_call");
    }

    /// <summary>The call strike at or above spot whose premium is closest to <paramref name="debit"/>.</summary>
    private static (decimal Strike, decimal Premium) BalancingCall(OptionContext c, DateTime expiry, decimal debit)
    {
        List<decimal> strikes = c
            .Market.OptionChain.Where(q =>
                OptionChainTools.SameAsset(q.Underlying, c.Underlying) && q.Right == OptionRight.Call && q.Expiry == expiry && q.Strike >= c.Spot
            )
            .Select(q => q.Strike)
            .Distinct()
            .ToList();
        if (strikes.Count == 0)
        {
            decimal increment = OptionChainTools.StrikeIncrement(c.Underlying, c.Spot);
            decimal first = Math.Ceiling(c.Spot / increment) * increment;
            for (decimal k = first; k <= c.Spot * 3m && strikes.Count < 1000; k += increment)
            {
                strikes.Add(k);
            }
        }

        return strikes
            .Select(k => (Strike: k, Premium: c.Premium(OptionRight.Call, k, expiry)))
            .OrderBy(x => Math.Abs(x.Premium - debit))
            .ThenByDescending(x => x.Strike)
            .First();
    }
}

/// <summary>"option:cash_secured_put": sell puts for coverage × cash / strike, so strike × quantity never exceeds the cash.</summary>
public sealed class CashSecuredPutCalculator : OptionSleeveCalculatorBase
{
    protected override string Strategy => OptionStrategies.CashSecuredPut;

    protected override void Build(OptionContext c)
    {
        if (c.Nav > 0m && c.CashUsd <= 0m)
        {
            c.Explanation["option_note"] = "No cash target: no puts (sold puts must be cash-secured).";
            return;
        }

        List<OptionPositionState>? kept = c.KeepExisting([new LegShape(OptionRight.Put, -1)]);
        DateTime expiry;
        decimal strike;
        string? name = null;
        if (kept is not null)
        {
            (strike, expiry, name) = (kept[0].Strike, kept[0].Expiry, kept[0].InstrumentName);
        }
        else
        {
            expiry = c.NewExpiry();
            strike = c.NewStrike(OptionRight.Put, expiry, c.Sleeve.PutMoneyness ?? 0.90m, c.Sleeve.PutDelta, "put");
        }

        decimal quantity = strike > 0m ? c.Coverage * c.CashUsd / strike : 0m;
        c.Explanation["option_cash_secured"] = $"{Fmt.Usd(c.CashUsd * c.Coverage)} USD for {Fmt.Num(quantity, 6)} {c.Underlying}";
        c.AddLeg(OptionRight.Put, strike, expiry, -quantity, "cash_secured_put", name);
    }
}

/// <summary>
/// "option:tail_hedge": buy out-of-the-money puts on the underlying held, sized by the annual premium budget
/// (BudgetPerYear × NAV, pro rata to the tenor) and never above coverage × the spot position.
/// </summary>
public sealed class TailHedgeCalculator : OptionSleeveCalculatorBase
{
    protected override string Strategy => OptionStrategies.TailHedge;

    protected override void Build(OptionContext c)
    {
        if (!c.TryCoveredQuantity(out decimal maxQuantity))
        {
            return;
        }

        List<OptionPositionState>? kept = c.KeepExisting([new LegShape(OptionRight.Put, 1)]);
        DateTime expiry;
        decimal strike;
        string? name = null;
        if (kept is not null)
        {
            (strike, expiry, name) = (kept[0].Strike, kept[0].Expiry, kept[0].InstrumentName);
        }
        else
        {
            expiry = c.NewExpiry();
            strike = c.NewStrike(OptionRight.Put, expiry, c.Sleeve.PutMoneyness ?? 0.75m, c.Sleeve.PutDelta, "put");
        }

        decimal quantity = maxQuantity;
        decimal premium = c.Premium(OptionRight.Put, strike, expiry);
        if (c.Sleeve.BudgetPerYear is > 0m && premium > 0m)
        {
            decimal days = (decimal)Math.Max(1d, (expiry - c.Market.AsOf).TotalDays);
            decimal budgetUsd = c.Sleeve.BudgetPerYear.Value * c.Nav * days / 365m;
            // Compare before dividing: a near-worthless kept put has a tiny premium, and budget / premium overflows decimal.
            quantity = budgetUsd >= maxQuantity * premium ? maxQuantity : budgetUsd / premium;
            c.Explanation["option_budget"] = $"{Fmt.Usd(budgetUsd)} USD for {Fmt.Num(days, 0)} days ({Fmt.Pct(c.Sleeve.BudgetPerYear.Value)} a year)";
        }

        c.Explanation["option_put_premium"] = $"{Fmt.Usd(premium)} per {c.Underlying}";
        c.AddLeg(OptionRight.Put, strike, expiry, quantity, "tail_hedge", name);
    }
}

/// <summary>Cover rules of client SMAs: sold calls covered by spot (or long calls), sold puts by cash or by a higher long put.</summary>
public static class OptionCover
{
    /// <summary>Human-readable violations; empty when every short leg is covered.</summary>
    public static List<string> Violations(TargetPortfolio target, decimal navUsd, MarketSnapshot market, string cashAsset)
    {
        var violations = new List<string>();
        const decimal tolerance = 1e-6m;
        decimal cashUsd = navUsd * target.SpotWeights.Where(kv => CashAssets.IsCash(kv.Key, cashAsset)).Sum(kv => kv.Value);
        decimal cashUsed = 0m;
        foreach (IGrouping<string, OptionLegTarget> group in target.OptionLegs.GroupBy(l => l.Underlying.ToUpperInvariant()))
        {
            decimal? price = MarketView.TryPrice(market, group.Key, cashAsset);
            decimal weight = target.SpotWeights.Where(kv => OptionChainTools.SameAsset(kv.Key, group.Key)).Sum(kv => kv.Value);
            decimal spotQuantity = price is > 0m ? navUsd * weight / price.Value : 0m;
            foreach (IGrouping<DateTime, OptionLegTarget> byExpiry in group.GroupBy(l => l.Expiry))
            {
                decimal shortCalls = -byExpiry.Where(l => l.Right == OptionRight.Call && l.Quantity < 0m).Sum(l => l.Quantity);
                decimal longCalls = byExpiry.Where(l => l.Right == OptionRight.Call && l.Quantity > 0m).Sum(l => l.Quantity);
                if (shortCalls > spotQuantity + longCalls + tolerance)
                {
                    violations.Add($"{group.Key} {byExpiry.Key:yyyy-MM-dd}: sold calls {shortCalls} exceed spot cover {spotQuantity}");
                }

                var longPuts = byExpiry.Where(l => l.Right == OptionRight.Put && l.Quantity > 0m).OrderByDescending(l => l.Strike).ToList();
                decimal longPutQuantity = longPuts.Sum(l => l.Quantity);
                foreach (OptionLegTarget shortPut in byExpiry.Where(l => l.Right == OptionRight.Put && l.Quantity < 0m))
                {
                    decimal sold = -shortPut.Quantity;
                    decimal coveredBySpread = longPuts.Any(l => l.Strike >= shortPut.Strike) ? Math.Min(sold, longPutQuantity) : 0m;
                    longPutQuantity -= coveredBySpread;
                    cashUsed += (sold - coveredBySpread) * shortPut.Strike;
                }
            }
        }

        if (cashUsed > cashUsd * (1m + tolerance) + tolerance)
        {
            violations.Add($"sold puts need {cashUsed} USD of cash but the cash sleeve is {cashUsd} USD");
        }

        return violations;
    }
}
