// Copied from Katalepsis Horizen.Ria/Backtests/BacktestSimulator.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;

namespace KatalepsisFT.Orbit.Backtests;

/// <summary>
/// Daily backtest of a model definition through the same <see cref="ITargetEngine"/> the live system uses.
/// <list type="bullet">
/// <item>At each close the engine sees a <see cref="MarketSnapshot"/> built only from history up to that close, and an
/// <see cref="AccountState"/> of the simulated book. It decides whether a rebalance is due.</item>
/// <item>A due target is executed at the <b>next</b> day's close (one-day signal delay). Every leg pays fee + half-spread
/// (default 10 bps per side) plus an optional square-root impact; target weights are applied to the NAV after costs.</item>
/// <item>Perps settle daily: PnL = signed notional × return; funding = annualised rate / 365 × notional, longs pay positive funding.</item>
/// <item>Options are priced with Black-Scholes on the volatility index (+ put skew), settle at intrinsic at expiry, and roll
/// whenever the engine's targets change.</item>
/// </list>
/// Pure and deterministic: no I/O, no clock.
/// </summary>
public sealed class BacktestSimulator(ITargetEngine engine)
{
    public BacktestSimulationResult Run(BacktestSimulationInput input) => new SimulationRun(engine, input).Execute();

    private readonly record struct OptionKey(string Underlying, OptionRight Right, decimal Strike, DateTime Expiry)
    {
        public static OptionKey Of(string underlying, OptionRight right, decimal strike, DateTime expiry) =>
            new(
                underlying.ToUpperInvariant(),
                right,
                strike,
                new DateTime(expiry.Ticks - expiry.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc)
            );
    }

    private sealed record TradePlan(
        Dictionary<string, decimal> Spot,
        Dictionary<string, decimal> Perp,
        Dictionary<OptionKey, decimal> Options,
        decimal CostUsd
    );

    private sealed class SimulationRun
    {
        private const int MaxBaseDepth = 5;
        private const double DefaultVolatility = 0.60;

        private readonly ITargetEngine _engine;
        private readonly BacktestSimulationInput _input;
        private readonly ModelDefinition _definition;
        private readonly List<ModelDefinition> _chain;
        private readonly MarketHistory _history;
        private readonly decimal _costFraction;
        private readonly bool _needsOptions;
        private readonly bool _needsIndex;
        private readonly HashSet<string> _optionUnderlyings;
        private readonly List<string> _notes = new();
        private bool _approximate;

        private decimal _cash;
        private readonly Dictionary<string, decimal> _spot = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, decimal> _perp = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<OptionKey, decimal> _options = new();
        private DateTime? _lastRebalance;
        private decimal _peak;

        private readonly Dictionary<string, int> _priceGaps = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _fundingGaps = new(StringComparer.OrdinalIgnoreCase);
        private readonly SortedSet<string> _unpriced = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<int>> _volFallbackDays = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<int>> _volDefaultDays = new(StringComparer.OrdinalIgnoreCase);
        private bool _negativeWeightSeen;
        private bool _leverageSeen;
        private bool _expiredLegSeen;

        public SimulationRun(ITargetEngine engine, BacktestSimulationInput input)
        {
            _engine = engine;
            _input = input;
            _definition = input.Definition;
            _chain = ResolveChain(input.Definition, input.BaseDefinitionResolver);
            _history = new MarketHistory(input.Data, _definition.CashAsset);
            _costFraction = input.Costs.CostBpsPerSide / 10_000m;
            _needsOptions = _chain.Any(d => d.Options is not null);
            _needsIndex = _chain.Any(d => d.Index is not null || d.Rule == ModelRules.Index);
            _optionUnderlyings = new HashSet<string>(
                _chain.Where(d => d.Options is not null).Select(d => d.Options!.Underlying),
                StringComparer.OrdinalIgnoreCase
            );
        }

        private IReadOnlyList<DateTime> Dates => _history.Dates;

        public BacktestSimulationResult Execute()
        {
            if (_input.InitialNavUsd <= 0m)
            {
                throw new BacktestDataException("The initial NAV must be positive.");
            }

            (int i0, int i1) = Window();
            AddNotes(_input.Data.Notes);
            if (_needsOptions)
            {
                MarkApproximate(
                    "Option legs are priced with Black-Scholes on the volatility index plus a put skew of +2 vol points per 10% out of the money; listed quotes were not used."
                );
            }

            if (_needsIndex && _input.Data.MarketCaps.Count == 0)
            {
                // The index calculator refuses an empty ranking on every day, so the run can only fail; say so up front.
                throw new BacktestDataException("No market-cap ranking is available for this index model, so its constituents cannot be chosen.");
            }

            if (_needsIndex && _input.Data.MarketCapsAreApproximate)
            {
                MarkApproximate("No market-cap history was available: today's ranking was applied to the whole period, so the constituents are approximate.");
            }

            _cash = _input.InitialNavUsd;
            _peak = _input.InitialNavUsd;
            var equity = new List<decimal>(i1 - i0 + 1);
            var turnover = new List<decimal>(i1 - i0 + 1);
            var costs = new List<decimal>(i1 - i0 + 1);
            TargetPortfolio? pending = null;
            DateTime pendingDecidedOn = default;
            bool initialAllocation = true;
            int rebalances = 0;
            decimal totalCosts = 0m;

            for (int i = i0; i <= i1; i++)
            {
                if (i > i0)
                {
                    MarkToMarket(i);
                }

                SettleExpiredOptions(i);
                decimal dayTurnover = 0m;
                decimal dayCost = 0m;
                if (pending is not null)
                {
                    (bool traded, decimal executedTurnover, decimal costUsd, decimal navBefore) = ExecuteTarget(pending, i);
                    pending = null;
                    if (traded)
                    {
                        // The move from all-cash to the first target is the initial allocation: costed, but not turnover.
                        dayTurnover = initialAllocation ? 0m : executedTurnover;
                        dayCost = costUsd / navBefore;
                        totalCosts += costUsd;
                        initialAllocation = false;
                        rebalances++;
                        // The decision day, as live: the proposal is generated and completed on the day the calendar says.
                        _lastRebalance = pendingDecidedOn;
                    }
                }

                decimal nav = Nav(i);
                if (nav <= 0m)
                {
                    throw new BacktestDataException($"The simulated NAV reached zero on {Dates[i]:yyyy-MM-dd}.");
                }

                _peak = Math.Max(_peak, nav);
                equity.Add(nav);
                turnover.Add(dayTurnover);
                costs.Add(dayCost);

                if (i < i1)
                {
                    TargetPortfolio target = Decide(i, nav);
                    if (target.RebalanceDue)
                    {
                        pending = target;
                        pendingDecidedOn = DayOf(i);
                    }
                }
            }

            AddDataNotes();
            var dates = Dates.Skip(i0).Take(i1 - i0 + 1).ToList();
            var model = new SimulatedPath
            {
                Name = _input.ModelName,
                Equity = equity,
                Turnover = turnover,
                Costs = costs,
                Metrics = BacktestMetricsCalculator.Compute(equity, turnover, costs),
            };

            return new BacktestSimulationResult
            {
                Dates = dates,
                Model = model,
                Benchmarks = BuildBenchmarks(i0, i1),
                IsApproximate = _approximate,
                Notes = _notes.ToList(),
                Rebalances = rebalances,
                TotalCostsUsd = totalCosts,
            };
        }

        // ---------------------------------------------------------------- set-up

        private static List<ModelDefinition> ResolveChain(ModelDefinition definition, Func<string, ModelDefinition?>? resolver)
        {
            var chain = new List<ModelDefinition> { definition };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ModelDefinition current = definition;
            while (resolver is not null && current.BaseModelCode is string code && chain.Count <= MaxBaseDepth && seen.Add(code))
            {
                ModelDefinition? next = resolver(code);
                if (next is null)
                {
                    break;
                }

                chain.Add(next);
                current = next;
            }

            return chain;
        }

        private (int First, int Last) Window()
        {
            int first = -1;
            int last = -1;
            for (int i = 0; i < Dates.Count; i++)
            {
                DateTime day = Dates[i].Date;
                if (first < 0 && day >= _input.Start.Date)
                {
                    first = i;
                }

                if (day <= _input.End.Date)
                {
                    last = i;
                }
            }

            if (first < 0 || last - first < 1)
            {
                throw new BacktestDataException(
                    $"The history has fewer than two days between {_input.Start:yyyy-MM-dd} and {_input.End:yyyy-MM-dd}."
                );
            }

            return (first, last);
        }

        // ---------------------------------------------------------------- daily accounting

        /// <summary>Perp PnL and funding for the day ending at close i, plus gap bookkeeping for held instruments.</summary>
        private void MarkToMarket(int i)
        {
            foreach ((string asset, decimal quantity) in _perp)
            {
                if (quantity == 0m)
                {
                    continue;
                }

                decimal? previous = _history.Price(asset, i - 1);
                decimal? current = _history.Price(asset, i);
                if (previous is null || current is null)
                {
                    continue;
                }

                _cash += quantity * (current.Value - previous.Value);
                if (_history.Funding(asset, i) is decimal funding)
                {
                    // Positive funding: longs pay shorts. Accrued on the notional at the previous close.
                    _cash -= quantity * previous.Value * funding / BacktestConstants.DaysPerYear;
                }
                else
                {
                    Increment(_fundingGaps, asset);
                }

                if (!_history.HasClose(asset, i))
                {
                    Increment(_priceGaps, asset);
                }
            }

            foreach ((string asset, decimal units) in _spot)
            {
                if (units != 0m && !_history.HasClose(asset, i) && !(_perp.TryGetValue(asset, out decimal q) && q != 0m))
                {
                    Increment(_priceGaps, asset);
                }
            }
        }

        private void SettleExpiredOptions(int i)
        {
            if (_options.Count == 0)
            {
                return;
            }

            DateTime valuation = _history.ValuationTime(i);
            foreach (OptionKey key in _options.Keys.Where(k => k.Expiry <= valuation).ToList())
            {
                decimal spot = _history.Price(key.Underlying, i) ?? 0m;
                decimal intrinsic = (decimal)OptionPricer.Intrinsic(key.Right, (double)spot, (double)key.Strike);
                _cash += _options[key] * intrinsic;
                _options.Remove(key);
            }
        }

        private decimal Nav(int i)
        {
            decimal nav = _cash;
            foreach ((string asset, decimal units) in _spot)
            {
                if (units != 0m)
                {
                    nav += units * (_history.Price(asset, i) ?? 0m);
                }
            }

            foreach ((OptionKey key, decimal quantity) in _options)
            {
                nav += quantity * OptionValue(key, i);
            }

            return nav;
        }

        private decimal OptionValue(OptionKey key, int i)
        {
            if (_history.Price(key.Underlying, i) is not decimal spot)
            {
                return 0m;
            }

            double years = (key.Expiry - _history.ValuationTime(i)).TotalDays / BacktestConstants.DaysPerYear;
            double vol = Volatility(key.Underlying, i);
            return (decimal)OptionPricer.Price(key.Right, (double)spot, (double)key.Strike, years, vol);
        }

        /// <summary>ATM volatility of an option underlying: the volatility index, else 30-day realised volatility, else 60%.</summary>
        private double Volatility(string underlying, int i)
        {
            if (_history.VolatilityIndex(underlying, i) is decimal index)
            {
                return (double)index;
            }

            if (_history.RealisedVolatility(underlying, i) is double realised && realised > 0)
            {
                MarkDay(_volFallbackDays, underlying, i);
                return realised;
            }

            MarkDay(_volDefaultDays, underlying, i);
            return DefaultVolatility;
        }

        // ---------------------------------------------------------------- decisions

        private TargetPortfolio Decide(int i, decimal nav)
        {
            MarketSnapshot snapshot = Snapshot(i);
            AccountState account = Account(i, nav);
            try
            {
                return _engine.Calculate(_definition, snapshot, account, _input.BaseDefinitionResolver);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"The target engine failed on {Dates[i]:yyyy-MM-dd}: {ex.Message}", ex);
            }
        }

        private MarketSnapshot Snapshot(int i)
        {
            var volIndex = new Dictionary<string, decimal>(_history.VolatilityIndexAt(i), StringComparer.OrdinalIgnoreCase);
            var atmVolatility = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (string underlying in _optionUnderlyings)
            {
                atmVolatility[underlying] = Volatility(underlying, i);
                volIndex[underlying] = (decimal)atmVolatility[underlying];
            }

            IReadOnlyList<OptionQuote> chain = atmVolatility.Count == 0
                ? Array.Empty<OptionQuote>()
                : new MarketHistory.LazyList<OptionQuote>(
                    () => atmVolatility.SelectMany(v => _history.SyntheticChain(v.Key, i, v.Value, _costFraction)).ToList()
                );

            return new MarketSnapshot
            {
                AsOf = DayOf(i),
                Prices = _history.PricesAt(i),
                DailyCloses = _history.ClosesUpTo(i),
                MarketCaps = _needsIndex ? _history.MarketCapsAt(Dates[i]) : Array.Empty<AssetMarketCap>(),
                FundingAnnualized = _history.TrailingFundingAt(i),
                OptionChain = chain,
                VolatilityIndex = volIndex,
            };
        }

        private AccountState Account(int i, decimal nav)
        {
            var spotWeights = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { [_definition.CashAsset] = _cash / nav };
            foreach ((string asset, decimal units) in _spot)
            {
                if (units != 0m)
                {
                    spotWeights[asset] = units * (_history.Price(asset, i) ?? 0m) / nav;
                }
            }

            var perpWeights = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach ((string asset, decimal quantity) in _perp)
            {
                if (quantity != 0m)
                {
                    perpWeights[asset] = quantity * (_history.Price(asset, i) ?? 0m) / nav;
                }
            }

            return new AccountState
            {
                NavUsd = nav,
                SpotWeights = spotWeights,
                PerpWeights = perpWeights,
                Options = _options
                    .Where(o => o.Value != 0m)
                    .Select(o => new OptionPositionState(
                        MarketHistory.InstrumentName(o.Key.Underlying, o.Key.Expiry, o.Key.Strike, o.Key.Right),
                        o.Key.Underlying,
                        o.Key.Right,
                        o.Key.Strike,
                        o.Key.Expiry,
                        o.Value
                    ))
                    .ToList(),
                CurrentConstituents = _spot.Where(s => s.Value > 0m).Select(s => s.Key).OrderBy(s => s, StringComparer.Ordinal).ToList(),
                LastRebalanceAt = _lastRebalance,
                PeakNavUsd = _peak,
            };
        }

        // ---------------------------------------------------------------- execution

        /// <returns>Whether anything traded, one-way turnover (fraction of NAV), cost in USD and the NAV before the trades.</returns>
        private (bool Traded, decimal Turnover, decimal CostUsd, decimal NavBefore) ExecuteTarget(TargetPortfolio target, int i)
        {
            decimal nav = Nav(i);
            if (nav <= 0m)
            {
                return (false, 0m, 0m, nav);
            }

            Dictionary<string, decimal> spotTargets = SpotTargets(target, i);
            Dictionary<string, decimal> perpTargets = PerpTargets(target, i);
            Dictionary<OptionKey, decimal> optionTargets = OptionTargets(target, i);

            // Target weights apply to the NAV after costs, so the trades fund their own costs (fixed point; costs are small).
            decimal navAfter = nav;
            TradePlan plan = Plan(spotTargets, perpTargets, optionTargets, navAfter, i);
            for (int iteration = 0; iteration < 50; iteration++)
            {
                decimal next = nav - plan.CostUsd;
                if (Math.Abs(next - navAfter) <= nav * 1e-15m)
                {
                    break;
                }

                navAfter = next;
                plan = Plan(spotTargets, perpTargets, optionTargets, navAfter, i);
            }

            decimal spotGross = 0m;
            decimal spotNet = 0m;
            foreach ((string asset, decimal delta) in plan.Spot)
            {
                decimal price = _history.Price(asset, i)!.Value;
                _spot[asset] = _spot.GetValueOrDefault(asset) + delta;
                _cash -= delta * price;
                spotGross += Math.Abs(delta * price);
                spotNet += delta * price;
            }

            decimal perpGross = 0m;
            foreach ((string asset, decimal delta) in plan.Perp)
            {
                decimal price = _history.Price(asset, i)!.Value;
                _perp[asset] = _perp.GetValueOrDefault(asset) + delta;
                perpGross += Math.Abs(delta * price);
            }

            foreach ((OptionKey key, decimal delta) in plan.Options)
            {
                _cash -= delta * OptionValue(key, i);
                decimal quantity = _options.GetValueOrDefault(key) + delta;
                if (Math.Abs(quantity) < 1e-12m)
                {
                    _options.Remove(key);
                }
                else
                {
                    _options[key] = quantity;
                }
            }

            _cash -= plan.CostUsd;
            RemoveDust();
            bool traded = plan.Spot.Count > 0 || plan.Perp.Count > 0 || plan.Options.Count > 0;
            decimal turnover = (0.5m * (spotGross + Math.Abs(spotNet)) + 0.5m * perpGross) / nav;
            return (traded, turnover, plan.CostUsd, nav);
        }

        private TradePlan Plan(
            Dictionary<string, decimal> spotTargets,
            Dictionary<string, decimal> perpTargets,
            Dictionary<OptionKey, decimal> optionTargets,
            decimal navAfter,
            int i
        )
        {
            decimal minTrade = Math.Max(0m, _definition.Rebalance.MinTradeUsd);
            decimal cost = 0m;
            var spot = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach ((string asset, decimal weight) in spotTargets)
            {
                decimal price = _history.Price(asset, i)!.Value;
                decimal delta = weight * navAfter / price - _spot.GetValueOrDefault(asset);
                decimal notional = Math.Abs(delta) * price;
                if (notional > 0m && notional >= minTrade)
                {
                    spot[asset] = delta;
                    cost += notional * _costFraction + Impact(asset, notional, i);
                }
            }

            var perp = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach ((string asset, decimal weight) in perpTargets)
            {
                decimal price = _history.Price(asset, i)!.Value;
                decimal delta = weight * navAfter / price - _perp.GetValueOrDefault(asset);
                decimal notional = Math.Abs(delta) * price;
                if (notional > 0m && notional >= minTrade)
                {
                    perp[asset] = delta;
                    cost += notional * _costFraction + Impact(asset, notional, i);
                }
            }

            var options = new Dictionary<OptionKey, decimal>();
            foreach ((OptionKey key, decimal quantity) in optionTargets)
            {
                decimal delta = quantity - _options.GetValueOrDefault(key);
                if (Math.Abs(delta) < 1e-12m)
                {
                    continue;
                }

                options[key] = delta;
                decimal spotPrice = _history.Price(key.Underlying, i) ?? 0m;
                decimal premium = Math.Abs(delta) * OptionValue(key, i);
                decimal fee = Math.Abs(delta) * spotPrice * _costFraction;
                cost += Math.Min(fee, premium * _input.Costs.OptionFeeCapOfPremium);
            }

            return new TradePlan(spot, perp, options, cost);
        }

        private decimal Impact(string asset, decimal notional, int i)
        {
            if (_input.Costs.ImpactCoefficient <= 0m || _input.Costs.AssumedAdvUsd <= 0m)
            {
                return 0m;
            }

            double sigma = _history.DailyVolatility(asset, i) ?? 0.0;
            double fraction = (double)_input.Costs.ImpactCoefficient * sigma * Math.Sqrt((double)(notional / _input.Costs.AssumedAdvUsd));
            return notional * (decimal)fraction;
        }

        private Dictionary<string, decimal> SpotTargets(TargetPortfolio target, int i)
        {
            var targets = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach ((string asset, decimal weight) in target.SpotWeights)
            {
                if (_history.IsCash(asset) || weight == 0m)
                {
                    continue;
                }

                if (weight < 0m)
                {
                    _negativeWeightSeen = true;
                    continue;
                }

                if (_history.Price(asset, i) is null)
                {
                    _unpriced.Add(asset);
                    continue;
                }

                targets[asset] = targets.GetValueOrDefault(asset) + weight;
            }

            decimal risky = targets.Values.Sum();
            if (risky > 1m + 1e-9m)
            {
                _leverageSeen = true;
                foreach (string asset in targets.Keys.ToList())
                {
                    targets[asset] /= risky;
                }
            }

            foreach (string held in _spot.Keys)
            {
                if (!targets.ContainsKey(held) && _spot[held] != 0m && _history.Price(held, i) is not null)
                {
                    targets[held] = 0m;
                }
            }

            return targets;
        }

        private Dictionary<string, decimal> PerpTargets(TargetPortfolio target, int i)
        {
            var targets = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach ((string asset, decimal weight) in target.PerpWeights)
            {
                if (weight == 0m)
                {
                    continue;
                }

                if (_history.Price(asset, i) is null)
                {
                    _unpriced.Add(asset);
                    continue;
                }

                targets[asset] = targets.GetValueOrDefault(asset) + weight;
            }

            foreach (string held in _perp.Keys)
            {
                if (!targets.ContainsKey(held) && _perp[held] != 0m && _history.Price(held, i) is not null)
                {
                    targets[held] = 0m;
                }
            }

            return targets;
        }

        private Dictionary<OptionKey, decimal> OptionTargets(TargetPortfolio target, int i)
        {
            DateTime valuation = _history.ValuationTime(i);
            var targets = new Dictionary<OptionKey, decimal>();
            foreach (OptionLegTarget leg in target.OptionLegs)
            {
                if (leg.Quantity == 0m)
                {
                    continue;
                }

                OptionKey key = OptionKey.Of(leg.Underlying, leg.Right, leg.Strike, leg.Expiry);
                if (key.Expiry <= valuation)
                {
                    _expiredLegSeen = true;
                    continue;
                }

                if (_history.Price(key.Underlying, i) is null)
                {
                    _unpriced.Add(key.Underlying);
                    continue;
                }

                targets[key] = targets.GetValueOrDefault(key) + leg.Quantity;
            }

            foreach (OptionKey held in _options.Keys)
            {
                targets.TryAdd(held, 0m);
            }

            return targets;
        }

        private void RemoveDust()
        {
            foreach (string asset in _spot.Where(s => Math.Abs(s.Value) < 1e-18m).Select(s => s.Key).ToList())
            {
                _spot.Remove(asset);
            }

            foreach (string asset in _perp.Where(s => Math.Abs(s.Value) < 1e-18m).Select(s => s.Key).ToList())
            {
                _perp.Remove(asset);
            }
        }

        // ---------------------------------------------------------------- benchmarks

        private List<SimulatedPath> BuildBenchmarks(int i0, int i1)
        {
            var benchmarks = new List<SimulatedPath>();
            if (_history.HasSeries("BTC") && !_history.IsCash("BTC"))
            {
                benchmarks.Add(Benchmark("HODL BTC", i0, i1, _ => new Dictionary<string, decimal> { ["BTC"] = 1m }, monthly: false));
                benchmarks.Add(Benchmark("60/40 BTC/USDC", i0, i1, _ => new Dictionary<string, decimal> { ["BTC"] = 0.6m }, monthly: true));
            }
            else
            {
                AddNote("The BTC benchmarks were skipped: the history has no BTC closes.");
            }

            List<string> universe = RiskyUniverse();
            if (universe.Count > 0)
            {
                benchmarks.Add(
                    Benchmark(
                        "Equal weight",
                        i0,
                        i1,
                        day =>
                        {
                            List<string> priced = universe.Where(a => _history.Price(a, day) is not null).ToList();
                            return priced.ToDictionary(a => a, _ => 1m / priced.Count, StringComparer.OrdinalIgnoreCase);
                        },
                        monthly: true
                    )
                );
            }

            return benchmarks;
        }

        /// <summary>Non-cash assets named by the model (and its base models); every risky asset of the history for a plain index.</summary>
        private List<string> RiskyUniverse()
        {
            var named = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ModelDefinition definition in _chain)
            {
                named.UnionWith(definition.Weights.Where(w => w.Value > 0m).Select(w => w.Key));
                named.UnionWith(definition.Universe);
                named.UnionWith(definition.Index?.Include ?? new List<string>());
                named.UnionWith(definition.Perp?.Assets ?? new List<string>());
                if (definition.Options is not null)
                {
                    named.Add(definition.Options.Underlying);
                }
            }

            List<string> universe = named.Where(a => !_history.IsCash(a) && _history.HasSeries(a)).ToList();
            if (universe.Count == 0)
            {
                universe = _history.RiskyAssets.Where(a => !_history.IsCash(a)).OrderBy(a => a, StringComparer.Ordinal).ToList();
            }

            return universe;
        }

        /// <summary>
        /// Frictionless benchmark with the model's one-day delay: weights decided at the first close are invested at the next close;
        /// monthly benchmarks rebalance at the first close of each month to the weights of the previous close.
        /// </summary>
        private SimulatedPath Benchmark(string name, int i0, int i1, Func<int, Dictionary<string, decimal>> weightsAt, bool monthly)
        {
            var units = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            decimal cash = _input.InitialNavUsd;
            var equity = new List<decimal>(i1 - i0 + 1);
            var turnover = new List<decimal>(i1 - i0 + 1);
            for (int i = i0; i <= i1; i++)
            {
                decimal value = cash + units.Sum(u => u.Value * (_history.Price(u.Key, i) ?? 0m));
                decimal dayTurnover = 0m;
                // Invest at the first close after the start where the weights can be bought (an asset listed later than
                // the start has no price yet), then follow the monthly calendar.
                bool first = units.Count == 0 && i > i0;
                if (first || (monthly && i > i0 + 1 && Dates[i].Month != Dates[i - 1].Month))
                {
                    Dictionary<string, decimal> weights = weightsAt(i - 1);
                    decimal gross = 0m;
                    decimal net = 0m;
                    var next = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                    foreach ((string asset, decimal weight) in weights)
                    {
                        if (_history.Price(asset, i) is decimal price && weight > 0m)
                        {
                            next[asset] = weight * value / price;
                        }
                    }

                    foreach (string asset in units.Keys.Union(next.Keys, StringComparer.OrdinalIgnoreCase).ToList())
                    {
                        decimal price = _history.Price(asset, i) ?? 0m;
                        decimal delta = (next.GetValueOrDefault(asset) - units.GetValueOrDefault(asset)) * price;
                        gross += Math.Abs(delta);
                        net += delta;
                    }

                    cash -= net;
                    units.Clear();
                    foreach ((string asset, decimal quantity) in next)
                    {
                        units[asset] = quantity;
                    }

                    dayTurnover = first || value <= 0m ? 0m : 0.5m * (gross + Math.Abs(net)) / value;
                }

                equity.Add(cash + units.Sum(u => u.Value * (_history.Price(u.Key, i) ?? 0m)));
                turnover.Add(dayTurnover);
            }

            var costs = new decimal[equity.Count];
            return new SimulatedPath
            {
                Name = name,
                Equity = equity,
                Turnover = turnover,
                Costs = costs,
                Metrics = BacktestMetricsCalculator.Compute(equity, turnover, costs),
            };
        }

        // ---------------------------------------------------------------- notes

        private void AddDataNotes()
        {
            foreach (string asset in _unpriced)
            {
                MarkApproximate($"{asset} had no price when a trade was due; its target weight stayed in cash.");
            }

            foreach ((string asset, int days) in _priceGaps.OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                MarkApproximate($"{asset} had no close on {days} day(s) while held; the last close was carried forward.");
            }

            foreach ((string asset, int days) in _fundingGaps.OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                MarkApproximate($"{asset} perp funding was unknown on {days} day(s) while a position was open; it was counted as zero.");
            }

            foreach ((string asset, HashSet<int> days) in _volFallbackDays.OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                MarkApproximate($"No volatility index for {asset} on {days.Count} day(s); 30-day realised volatility was used for option prices.");
            }

            foreach ((string asset, HashSet<int> days) in _volDefaultDays.OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                MarkApproximate(
                    $"No volatility index and too little history for {asset} on {days.Count} day(s); a {DefaultVolatility * 100:0}% volatility was assumed."
                );
            }

            if (_negativeWeightSeen)
            {
                AddNote("The engine returned negative spot weights; they were treated as zero (spot is long-only).");
            }

            if (_leverageSeen)
            {
                AddNote("The engine returned risky spot weights above 100%; they were scaled down (spot never borrows).");
            }

            if (_expiredLegSeen)
            {
                AddNote("Option legs that had already expired at execution were skipped.");
            }
        }

        private void MarkApproximate(string note)
        {
            _approximate = true;
            AddNote(note);
        }

        private void AddNote(string note)
        {
            if (!string.IsNullOrWhiteSpace(note) && !_notes.Contains(note))
            {
                _notes.Add(note);
            }
        }

        private void AddNotes(IEnumerable<string> notes)
        {
            foreach (string note in notes)
            {
                AddNote(note);
            }
        }

        private static void MarkDay(Dictionary<string, HashSet<int>> days, string asset, int i)
        {
            if (!days.TryGetValue(asset, out HashSet<int>? set))
            {
                set = new HashSet<int>();
                days[asset] = set;
            }

            set.Add(i);
        }

        private static void Increment(Dictionary<string, int> counter, string key) => counter[key] = counter.GetValueOrDefault(key) + 1;

        private DateTime DayOf(int i) => DateTime.SpecifyKind(Dates[i].Date, DateTimeKind.Utc);
    }
}
