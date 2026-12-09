// Copied from Katalepsis Horizen.Ria.Tests/Backtests/BacktestSimulatorTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Backtests;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using Shouldly;
using static KatalepsisFT.Orbit.Tests.Backtests.BacktestTestData;

namespace KatalepsisFT.Orbit.Tests.Backtests;

public class BacktestSimulatorTests
{
    private const decimal Bps10 = 0.001m;

    [Fact]
    public void Static_100pct_btc_equals_hodl_minus_the_initial_cost()
    {
        HistoricalDataset data = Dataset(200, new() { ["BTC"] = RandomWalk(200, 40_000m, seed: 7) });
        FakeEngine engine = FakeEngine.Fixed(new() { ["BTC"] = 1m }, everyDay: true);

        BacktestSimulationResult result = new BacktestSimulator(engine).Run(Input(Static(("BTC", 1m)), data));

        SimulatedPath hodl = result.Benchmarks.Single(b => b.Name == "HODL BTC");
        result.Model.Equity[0].ShouldBe(1_000_000m);
        hodl.Equity[0].ShouldBe(1_000_000m);
        for (int k = 1; k < result.Dates.Count; k++)
        {
            Relative(result.Model.Equity[k], hodl.Equity[k] / (1m + Bps10)).ShouldBeLessThan(1e-12m);
        }

        result.Rebalances.ShouldBe(1, "100% BTC never drifts, so daily checks trade nothing after the first allocation");
        result.IsApproximate.ShouldBeFalse();
        result.Notes.ShouldBeEmpty();
    }

    [Fact]
    public void Targets_are_executed_at_the_next_close_and_the_engine_never_sees_the_future()
    {
        HistoricalDataset data = Dataset(5, new() { ["BTC"] = [100m, 110m, 121m, 121m, 133.1m] });
        FakeEngine engine = FakeEngine.Fixed(new() { ["BTC"] = 1m });

        BacktestSimulationResult result = new BacktestSimulator(engine).Run(Input(Static(("BTC", 1m)), data));

        // Decided at the close of day 0, bought at the close of day 1: the +10% of day 1 is missed.
        decimal invested = 1_000_000m / (1m + Bps10);
        Relative(result.Model.Equity[1], invested).ShouldBeLessThan(1e-12m);
        Relative(result.Model.Equity[2], invested * 1.1m).ShouldBeLessThan(1e-12m);
        Relative(result.Model.Equity[4], invested * 1.21m).ShouldBeLessThan(1e-12m);

        engine.Calls.Count.ShouldBe(4, "no decision at the last close");
        for (int k = 0; k < engine.Calls.Count; k++)
        {
            MarketSnapshot market = engine.Calls[k].Market;
            market.AsOf.ShouldBe(Day0.AddDays(k));
            market.DailyCloses["BTC"].Count.ShouldBe(k + 1);
            market.DailyCloses["BTC"][^1].ShouldBe(data.Closes["BTC"][k]!.Value);
            market.Prices["BTC"].ShouldBe(data.Closes["BTC"][k]!.Value);
            market.Prices["USDC"].ShouldBe(1m);
        }

        engine.Calls[0].Account.SpotWeights["USDC"].ShouldBe(1m);
        engine.Calls[0].Account.LastRebalanceAt.ShouldBeNull();
        engine.Calls[1].Account.SpotWeights["BTC"].ShouldBe(1m, 1e-12m);
        engine.Calls[1].Account.LastRebalanceAt.ShouldBe(Day0, "the decision day, as live, so a daily calendar is due again the next day");
        engine.Calls[1].Account.CurrentConstituents.ShouldBe(["BTC"]);
        engine.Calls[3].Account.PeakNavUsd.ShouldBe(result.Model.Equity[3]);
    }

    [Fact]
    public void Costs_are_charged_per_traded_notional_and_reported_as_cost_drag()
    {
        int days = 120;
        HistoricalDataset data = Dataset(days, new() { ["BTC"] = RandomWalk(days, 50_000m, seed: 3) });
        ModelDefinition definition = Static(("BTC", 0.5m), ("USDC", 0.5m));

        BacktestSimulationResult result = new BacktestSimulator(
            FakeEngine.Fixed(new() { ["BTC"] = 0.5m, ["USDC"] = 0.5m }, everyDay: true)
        ).Run(Input(definition, data));
        BacktestSimulationResult free = new BacktestSimulator(
            FakeEngine.Fixed(new() { ["BTC"] = 0.5m, ["USDC"] = 0.5m }, everyDay: true)
        ).Run(Input(definition, data, costBps: 0m));

        // Initial allocation: 50% of the post-cost NAV bought at 10 bps.
        result.Model.Costs[1].ShouldBe(0.5m * Bps10 / (1m + 0.5m * Bps10), 1e-15m);
        result.Model.Turnover[1].ShouldBe(0m, "the initial allocation is excluded from turnover");

        // Daily rebalances back to 50/50: cost = 10 bps × one-way turnover (one risky leg against cash).
        int trades = 0;
        for (int k = 2; k < days; k++)
        {
            result.Model.Costs[k].ShouldBe(result.Model.Turnover[k] * Bps10, 1e-15m);
            trades += result.Model.Turnover[k] > 0m ? 1 : 0;
        }

        trades.ShouldBeGreaterThan(days / 2);
        decimal years = (days - 1) / 365m;
        result.Model.Metrics.CostDrag!.Value.ShouldBe(Math.Round(result.Model.Costs.Sum() / years, 6), 1e-6m);
        result.Model.Metrics.Turnover!.Value.ShouldBe(Math.Round(result.Model.Turnover.Sum() / years, 6), 1e-6m);
        result.TotalCostsUsd.ShouldBeGreaterThan(0m);

        free.Model.Metrics.CostDrag.ShouldBe(0m);
        free.Model.Equity[^1].ShouldBeGreaterThan(result.Model.Equity[^1]);
    }

    [Fact]
    public void Basis_trade_is_flat_to_price_and_earns_funding()
    {
        int days = 90;
        decimal?[] btc = RandomWalk(days, 30_000m, seed: 11);
        HistoricalDataset data = Dataset(days, new() { ["BTC"] = btc }, funding: new() { ["BTC"] = Constant(days, 0.10m) });
        ModelDefinition definition = Static(("BTC", 0.5m), ("USDC", 0.5m));
        definition.Perp = new PerpSleeve { Mode = "basis", Assets = ["BTC"], HedgeRatio = 1m };
        FakeEngine engine = FakeEngine.Fixed(new() { ["BTC"] = 0.5m, ["USDC"] = 0.5m }, perp: new() { ["BTC"] = -0.5m });

        BacktestSimulationResult result = new BacktestSimulator(engine).Run(Input(definition, data));

        // Spot leg and perp leg each trade half of the post-cost NAV at 10 bps.
        decimal navAfter = 1_000_000m / (1m + Bps10);
        decimal units = 0.5m * navAfter / btc[1]!.Value;
        decimal expected = navAfter;
        for (int k = 2; k < days; k++)
        {
            expected += units * btc[k - 1]!.Value * 0.10m / 365m;
            Relative(result.Model.Equity[k], expected).ShouldBeLessThan(1e-12m);
        }

        engine.Calls[^1].Account.PerpWeights["BTC"].ShouldBeLessThan(0m);
        result.IsApproximate.ShouldBeFalse();
    }

    [Fact]
    public void Shorts_pay_negative_funding()
    {
        int days = 20;
        HistoricalDataset data = Dataset(
            days,
            new() { ["BTC"] = Constant(days, 20_000m) },
            funding: new() { ["BTC"] = Constant(days, -0.365m) }
        );
        FakeEngine engine = FakeEngine.Fixed(new() { ["USDC"] = 1m }, perp: new() { ["BTC"] = -1m });

        BacktestSimulationResult result = new BacktestSimulator(engine).Run(Input(Static(("USDC", 1m)), data, costBps: 0m));

        // Short 1× NAV at −36.5% a year: the short pays 0.1% of notional per day.
        result.Model.Equity[2].ShouldBe(1_000_000m - 1_000m, 1e-6m);
        result.Model.Equity[^1].ShouldBeLessThan(result.Model.Equity[2]);
    }

    [Fact]
    public void Covered_call_caps_the_upside_at_expiry()
    {
        int days = 45;
        var btc = new decimal?[days];
        for (int k = 0; k < days; k++)
        {
            btc[k] = k <= 1 ? 100m : Math.Min(150m, 100m + (k - 1) * 2.5m);
        }

        DateTime expiry = Day0.AddDays(30).AddHours(8);
        HistoricalDataset data = Dataset(days, new() { ["BTC"] = btc }, volIndex: new() { ["BTC"] = Constant(days, 0.5m) });
        ModelDefinition definition = Static(("BTC", 1m));
        definition.Options = new OptionSleeve { Strategy = "covered_call", Underlying = "BTC", CallMoneyness = 1.10m, TenorDays = 30 };
        var engine = new FakeEngine(
            (_, account) =>
                new TargetPortfolio
                {
                    SpotWeights = new() { ["BTC"] = 1m },
                    OptionLegs = [FakeEngine.Leg("BTC", OptionRight.Call, 110m, expiry, -1_000m)],
                    RebalanceDue = account.LastRebalanceAt is null,
                }
        );

        BacktestSimulationResult result = new BacktestSimulator(engine).Run(Input(definition, data, nav: 100_000m));

        double years = (expiry - Day0.AddDays(2)).TotalDays / 365.0;
        decimal premium = 1_000m * (decimal)OptionPricer.Price(OptionRight.Call, 100, 110, years, 0.5);
        decimal optionFee = Math.Min(Bps10 * 1_000m * 100m, 0.125m * premium);
        decimal units = (100_000m - optionFee) / (1m + Bps10) / 100m;
        decimal expected = units * 150m + premium - 1_000m * (150m - 110m);

        Relative(result.Model.Equity[^1], expected).ShouldBeLessThan(1e-9m);
        result.Model.Equity[^1].ShouldBeLessThanOrEqualTo(100_000m * 1.10m + premium);
        result.Benchmarks.Single(b => b.Name == "HODL BTC").Equity[^1].ShouldBe(150_000m, 1e-6m);
        engine.Calls[29].Account.Options.Count.ShouldBe(1, "held until the expiry close");
        engine.Calls[30].Account.Options.ShouldBeEmpty("settled at intrinsic at the expiry close");
        engine.Calls[1].Market.OptionChain.ShouldNotBeEmpty();
        engine.Calls[1].Market.VolatilityIndex["BTC"].ShouldBe(0.5m);
        result.IsApproximate.ShouldBeTrue();
        result.Notes.ShouldContain(n => n.Contains("Black-Scholes"));
    }

    [Fact]
    public void Index_model_without_any_market_cap_ranking_fails_clearly_instead_of_at_the_first_decision()
    {
        HistoricalDataset data = Dataset(30, new() { ["BTC"] = RandomWalk(30, 100m, 1), ["ETH"] = RandomWalk(30, 10m, 2) });
        var definition = new ModelDefinition { Rule = ModelRules.Index, Index = new IndexRules { Count = 2 } };

        BacktestDataException error = Should.Throw<BacktestDataException>(() => new BacktestSimulator(TargetEngine.CreateDefault()).Run(Input(definition, data)));

        error.Message.ShouldContain("market-cap ranking");
    }

    [Fact]
    public void Index_model_on_todays_ranking_runs_with_the_real_engine_and_is_approximate()
    {
        AssetMarketCap Cap(string symbol, int rank) => new(symbol, 1_000_000_000_000m / rank, rank, 1_000_000_000m, []);
        HistoricalDataset data = Dataset(
            30,
            new() { ["BTC"] = RandomWalk(30, 100m, 1), ["ETH"] = RandomWalk(30, 10m, 2) },
            caps: [(Day0, [Cap("BTC", 1), Cap("ETH", 2)])],
            approximateCaps: true
        );
        var definition = new ModelDefinition { Rule = ModelRules.Index, Index = new IndexRules { Count = 2, CapWeight = 0.6m } };

        BacktestSimulationResult result = new BacktestSimulator(TargetEngine.CreateDefault()).Run(Input(definition, data));

        result.IsApproximate.ShouldBeTrue();
        result.Notes.ShouldContain(n => n.Contains("today's ranking"));
        result.Rebalances.ShouldBeGreaterThan(0);
        result.Model.Equity.Count.ShouldBe(30);
    }

    [Fact]
    public void Daily_calendar_rebalances_every_day_with_the_real_engine()
    {
        int days = 40;
        HistoricalDataset data = Dataset(days, new() { ["BTC"] = RandomWalk(days, 50_000m, seed: 11) });
        ModelDefinition definition = Static(("BTC", 0.5m), ("USDC", 0.5m));
        definition.Rebalance.Band = 1m; // only the calendar can make a day due

        BacktestSimulationResult result = new BacktestSimulator(TargetEngine.CreateDefault()).Run(Input(definition, data));

        result.Rebalances.ShouldBe(days - 1, "decided at every close, executed at the next one");
    }

    [Fact]
    public void Hodl_benchmark_invests_on_the_first_day_btc_has_a_price()
    {
        decimal?[] btc = RandomWalk(40, 100m, seed: 5);
        for (int k = 0; k < 10; k++)
        {
            btc[k] = null; // listed only from day 10
        }

        HistoricalDataset data = Dataset(40, new() { ["BTC"] = btc });
        FakeEngine engine = FakeEngine.Fixed(new() { ["BTC"] = 1m }, everyDay: true);

        BacktestSimulationResult result = new BacktestSimulator(engine).Run(Input(Static(("BTC", 1m)), data));

        SimulatedPath hodl = result.Benchmarks.Single(b => b.Name == "HODL BTC");
        hodl.Equity[10].ShouldBe(1_000_000m);
        Relative(hodl.Equity[^1], 1_000_000m * btc[^1]!.Value / btc[10]!.Value).ShouldBeLessThan(1e-12m);
    }

    [Fact]
    public void Index_model_sees_the_latest_ranking_at_or_before_each_day()
    {
        AssetMarketCap Cap(string symbol, int rank) => new(symbol, 1_000m / rank, rank, 1m, []);
        var caps = new List<(DateTime, IReadOnlyList<AssetMarketCap>)>
        {
            (Day0, [Cap("BTC", 1), Cap("ETH", 2)]),
            (Day0.AddDays(10), [Cap("ETH", 1), Cap("BTC", 2)]),
        };
        HistoricalDataset data = Dataset(20, new() { ["BTC"] = Constant(20, 100m), ["ETH"] = Constant(20, 10m) }, caps: caps);
        var definition = new ModelDefinition { Rule = ModelRules.Index, Index = new IndexRules { Count = 2 } };
        FakeEngine engine = FakeEngine.Fixed(new() { ["BTC"] = 0.5m, ["ETH"] = 0.5m });

        BacktestSimulationResult result = new BacktestSimulator(engine).Run(Input(definition, data));

        engine.Calls[5].Market.MarketCaps[0].Symbol.ShouldBe("BTC");
        engine.Calls[9].Market.MarketCaps[0].Symbol.ShouldBe("BTC");
        engine.Calls[10].Market.MarketCaps[0].Symbol.ShouldBe("ETH");
        result.IsApproximate.ShouldBeFalse();
    }

    [Fact]
    public void Missing_volatility_index_falls_back_to_realised_volatility()
    {
        int days = 40;
        HistoricalDataset data = Dataset(days, new() { ["BTC"] = RandomWalk(days, 100m, 5) });
        ModelDefinition definition = Static(("BTC", 1m));
        definition.Options = new OptionSleeve { Strategy = "covered_call", Underlying = "BTC" };
        FakeEngine engine = FakeEngine.Fixed(new() { ["BTC"] = 1m });

        BacktestSimulationResult result = new BacktestSimulator(engine).Run(Input(definition, data));

        result.IsApproximate.ShouldBeTrue();
        result.Notes.ShouldContain(n => n.Contains("realised volatility"));
        decimal realised = engine.Calls[^1].Market.VolatilityIndex["BTC"];
        realised.ShouldBeGreaterThan(0.2m);
        realised.ShouldBeLessThan(2m);
    }

    [Fact]
    public void Missing_funding_and_unpriced_targets_are_flagged()
    {
        int days = 30;
        HistoricalDataset data = Dataset(
            days,
            new() { ["BTC"] = RandomWalk(days, 100m, 9) },
            notes: ["SOL history starts later than requested."]
        );
        FakeEngine engine = FakeEngine.Fixed(new() { ["BTC"] = 0.4m, ["ETH"] = 0.3m, ["USDC"] = 0.3m }, perp: new() { ["BTC"] = -0.4m });

        BacktestSimulationResult result = new BacktestSimulator(engine).Run(Input(Static(("BTC", 0.4m), ("ETH", 0.3m), ("USDC", 0.3m)), data));

        result.IsApproximate.ShouldBeTrue();
        result.Notes.ShouldContain("SOL history starts later than requested.");
        result.Notes.ShouldContain(n => n.StartsWith("ETH had no price"));
        result.Notes.ShouldContain(n => n.StartsWith("BTC perp funding was unknown"));
        engine.Calls[^1].Account.SpotWeights.ContainsKey("ETH").ShouldBeFalse();
        engine.Calls[1].Account.SpotWeights["USDC"].ShouldBe(0.6m, 0.001m, "ETH's weight stays in cash");
    }

    [Fact]
    public void Price_gaps_while_held_are_carried_forward_and_flagged()
    {
        decimal?[] btc = Constant(10, 100m);
        btc[5] = null;
        HistoricalDataset data = Dataset(10, new() { ["BTC"] = btc });

        BacktestSimulationResult result = new BacktestSimulator(FakeEngine.Fixed(new() { ["BTC"] = 1m })).Run(
            Input(Static(("BTC", 1m)), data)
        );

        result.Model.Equity[5].ShouldBe(result.Model.Equity[4]);
        result.IsApproximate.ShouldBeTrue();
        result.Notes.ShouldContain(n => n.StartsWith("BTC had no close on 1 day(s)"));
    }

    [Fact]
    public void Overlay_resolver_is_passed_to_the_engine_and_base_sleeves_count()
    {
        HistoricalDataset data = Dataset(
            20,
            new() { ["BTC"] = RandomWalk(20, 100m, 4) },
            volIndex: new() { ["BTC"] = Constant(20, 0.6m) }
        );
        ModelDefinition baseDefinition = Static(("BTC", 1m));
        baseDefinition.Options = new OptionSleeve { Strategy = "tail_hedge", Underlying = "BTC" };
        var overlay = new ModelDefinition { Rule = ModelRules.Overlay, BaseModelCode = "core-balanced" };
        FakeEngine engine = FakeEngine.Fixed(new() { ["BTC"] = 1m });

        BacktestSimulationResult result = new BacktestSimulator(engine).Run(
            Input(overlay, data, resolver: code => code == "core-balanced" ? baseDefinition : null)
        );

        engine.Calls[0].Resolver!("core-balanced").ShouldBeSameAs(baseDefinition);
        engine.Calls[0].Market.OptionChain.ShouldNotBeEmpty();
        result.IsApproximate.ShouldBeTrue();
        result.Benchmarks.Select(b => b.Name).ShouldBe(["HODL BTC", "60/40 BTC/USDC", "Equal weight"]);
    }

    [Fact]
    public void Benchmarks_rebalance_monthly_without_costs()
    {
        int days = 70;
        HistoricalDataset data = Dataset(days, new() { ["BTC"] = RandomWalk(days, 100m, 21) });

        BacktestSimulationResult result = new BacktestSimulator(FakeEngine.Fixed(new() { ["BTC"] = 1m })).Run(
            Input(Static(("BTC", 1m)), data)
        );

        SimulatedPath sixtyForty = result.Benchmarks.Single(b => b.Name == "60/40 BTC/USDC");
        sixtyForty.Equity[1].ShouldBe(1_000_000m, 1e-9m);
        sixtyForty.Metrics.CostDrag.ShouldBe(0m);
        int rebalanceDays = sixtyForty.Turnover.Count(t => t > 0m);
        rebalanceDays.ShouldBe(2, "Feb 1 and Mar 1; the initial allocation is excluded");
    }

    [Fact]
    public void Too_short_window_fails_with_a_clear_error()
    {
        HistoricalDataset data = Dataset(1, new() { ["BTC"] = [100m] });

        Should
            .Throw<BacktestDataException>(() => new BacktestSimulator(FakeEngine.Fixed(new() { ["BTC"] = 1m })).Run(Input(Static(("BTC", 1m)), data)))
            .Message.ShouldContain("fewer than two days");
    }

    [Fact]
    public void Engine_failure_names_the_day()
    {
        HistoricalDataset data = Dataset(5, new() { ["BTC"] = Constant(5, 100m) });
        var engine = new FakeEngine((_, _) => throw new InvalidOperationException("boom"));

        Should
            .Throw<InvalidOperationException>(() => new BacktestSimulator(engine).Run(Input(Static(("BTC", 1m)), data)))
            .Message.ShouldBe("The target engine failed on 2024-01-01: boom");
    }
}
