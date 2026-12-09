// Copied from Katalepsis Horizen.Ria.Tests/Engine/EngineMathTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine.Common;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Engine;

public class WeightMathTests
{
    [Fact]
    public void WithCash_puts_the_remainder_in_cash_and_sums_to_exactly_one()
    {
        Dictionary<string, decimal> weights = WeightMath.WithCash(
            new Dictionary<string, decimal> { ["BTC"] = 1m / 3m, ["ETH"] = 1m / 3m, ["USDC"] = 0.9m },
            "USDC"
        );

        weights.Values.Sum().ShouldBe(1m);
        weights["BTC"].ShouldBe(WeightMath.Truncate(1m / 3m));
        weights["USDC"].ShouldBe(1m - 2 * WeightMath.Truncate(1m / 3m));
    }

    [Fact]
    public void WithCash_scales_down_risky_weights_above_one_and_drops_negatives()
    {
        Dictionary<string, decimal> weights = WeightMath.WithCash(
            new Dictionary<string, decimal> { ["BTC"] = 0.9m, ["ETH"] = 0.6m, ["SOL"] = -0.2m },
            "USDC"
        );

        weights["SOL"].ShouldBe(0m);
        weights["BTC"].ShouldBe(0.6m);
        weights["ETH"].ShouldBe(0.4m);
        weights["USDC"].ShouldBe(0m);
        weights.Values.Sum().ShouldBe(1m);
    }

    [Fact]
    public void CapAndRedistribute_caps_iteratively_and_keeps_the_total()
    {
        var scores = new Dictionary<string, decimal> { ["A"] = 70m, ["B"] = 15m, ["C"] = 10m, ["D"] = 5m };

        Dictionary<string, decimal> weights = WeightMath.CapAndRedistribute(scores, 0.30m);

        weights["A"].ShouldBe(0.30m);
        weights["B"].ShouldBe(0.30m);
        weights.Values.Sum().ShouldBe(1m, 1e-9m);
        weights.Values.ShouldAllBe(w => w <= 0.30m);
        (weights["C"] / weights["D"]).ShouldBe(2m, 1e-6m);
    }

    [Fact]
    public void CapAndRedistribute_uses_equal_weights_when_the_cap_is_infeasible()
    {
        var scores = new Dictionary<string, decimal> { ["A"] = 9m, ["B"] = 1m };

        Dictionary<string, decimal> weights = WeightMath.CapAndRedistribute(scores, 0.25m);

        weights["A"].ShouldBe(0.5m);
        weights["B"].ShouldBe(0.5m);
    }

    [Fact]
    public void CapToCash_moves_the_excess_to_cash()
    {
        var weights = new Dictionary<string, decimal> { ["BTC"] = 0.8m, ["ETH"] = 0.2m, ["USDC"] = 0m };

        decimal excess = WeightMath.CapToCash(weights, "USDC", 0.5m);

        excess.ShouldBe(0.3m);
        weights["BTC"].ShouldBe(0.5m);
        weights["USDC"].ShouldBe(0.3m);
        weights.Values.Sum().ShouldBe(1m);
    }
}

public class IndicatorTests
{
    [Fact]
    public void Sma_and_return_need_the_full_window()
    {
        List<decimal> closes = EngineTestData.Line(1m, 10m, 10);

        Indicators.Sma(closes, 4).ShouldBe(8.5d, 1e-9);
        double.IsNaN(Indicators.Sma(closes, 11)).ShouldBeTrue();
        Indicators.Return(closes, 9).ShouldBe(9d, 1e-9);
        double.IsNaN(Indicators.Return(closes, 10)).ShouldBeTrue();
    }

    [Fact]
    public void Realized_vol_is_annualised_sample_std_of_daily_returns()
    {
        List<decimal> closes = [100m, 110m, 99m, 108.9m];

        double vol = Indicators.RealizedVol(closes, 3);

        double expected = Indicators.StdDev([0.1, -0.1, 0.1]) * Math.Sqrt(365d);
        vol.ShouldBe(expected, 1e-9);
        double.IsNaN(Indicators.RealizedVol(closes, 4)).ShouldBeTrue();
    }

    [Fact]
    public void Drawdown_from_high_uses_the_lookback_window()
    {
        List<decimal> closes = [50m, 200m, 100m, 120m, 90m];

        Indicators.DrawdownFromHigh(closes, 4).ShouldBe(-0.55d, 1e-9);
        Indicators.DrawdownFromHigh(closes, 3).ShouldBe(-0.25d, 1e-9);
    }

    [Fact]
    public void Ledoit_wolf_is_symmetric_and_between_sample_and_target()
    {
        double[,] returns = Matrix(
            EngineTestData.Walk(100m, 61, 0, 0.03, 1),
            EngineTestData.Walk(100m, 61, 0, 0.05, 2),
            EngineTestData.Walk(100m, 61, 0, 0.02, 3)
        );

        double[,] shrunk = Indicators.LedoitWolf(returns);

        for (int a = 0; a < 3; a++)
        {
            shrunk[a, a].ShouldBeGreaterThan(0d);
            for (int b = 0; b < 3; b++)
            {
                shrunk[a, b].ShouldBe(shrunk[b, a], 1e-15);
            }
        }
    }

    [Fact]
    public void Min_variance_respects_cap_and_beats_equal_weights()
    {
        double[,] cov = { { 0.04, 0.01, 0.0 }, { 0.01, 0.09, 0.0 }, { 0.0, 0.0, 0.01 } };

        double[] w = Indicators.MinVarianceWeights(cov, 0.5);

        w.Sum().ShouldBe(1d, 1e-9);
        w.ShouldAllBe(x => x >= -1e-12 && x <= 0.5 + 1e-9);
        w[2].ShouldBe(0.5d, 1e-6);
        Variance(cov, w).ShouldBeLessThan(Variance(cov, [1d / 3, 1d / 3, 1d / 3]));
    }

    [Fact]
    public void Min_variance_matches_the_unconstrained_solution_when_the_cap_does_not_bind()
    {
        double[,] cov = { { 0.04, 0.0 }, { 0.0, 0.01 } };

        double[] w = Indicators.MinVarianceWeights(cov, 1.0);

        w[0].ShouldBe(0.2d, 1e-6);
        w[1].ShouldBe(0.8d, 1e-6);
    }

    [Fact]
    public void Projection_onto_the_capped_simplex_is_feasible()
    {
        double[] projected = Indicators.ProjectOntoCappedSimplex([0.9, 0.5, -0.4, 0.1], 0.4);

        projected.Sum().ShouldBe(1d, 1e-9);
        projected.ShouldAllBe(x => x >= 0d && x <= 0.4 + 1e-9);
    }

    private static double Variance(double[,] cov, double[] w)
    {
        double v = 0d;
        for (int a = 0; a < w.Length; a++)
        {
            for (int b = 0; b < w.Length; b++)
            {
                v += w[a] * cov[a, b] * w[b];
            }
        }

        return v;
    }

    private static double[,] Matrix(params List<decimal>[] series) => Indicators.ReturnMatrix(series, 60)!;
}

public class RebalanceCalendarTests
{
    private static readonly DateTime Tuesday = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("daily", "2026-10-26", true)]
    [InlineData("daily", "2026-10-27", false)]
    [InlineData("weekly", "2026-10-25", true)]
    [InlineData("weekly", "2026-10-26", false)]
    [InlineData("monthly", "2026-09-30", true)]
    [InlineData("monthly", "2026-10-01", false)]
    [InlineData("quarterly", "2026-09-30", true)]
    [InlineData("quarterly", "2026-10-01", false)]
    [InlineData("unknown", "2026-09-30", true)]
    public void Due_when_not_rebalanced_since_the_last_scheduled_date(string calendar, string last, bool due)
    {
        DateTime lastRebalance = DateTime.SpecifyKind(DateTime.Parse(last, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);

        RebalanceCalendar.IsDue(calendar, Tuesday, lastRebalance).ShouldBe(due);
    }

    [Fact]
    public void Never_rebalanced_is_always_due()
    {
        RebalanceCalendar.IsDue("quarterly", Tuesday, null).ShouldBeTrue();
    }

    [Fact]
    public void Monthly_waits_for_the_first_trading_day()
    {
        // 1 August 2026 is a Saturday: the first trading day is Monday 3 August.
        var saturday = new DateTime(2026, 8, 1, 10, 0, 0, DateTimeKind.Utc);
        var monday = new DateTime(2026, 8, 3, 10, 0, 0, DateTimeKind.Utc);
        var lastInJuly = new DateTime(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc);

        RebalanceCalendar.LastScheduledDate("monthly", saturday).ShouldBe(lastInJuly.Date);
        RebalanceCalendar.IsDue("monthly", saturday, lastInJuly).ShouldBeFalse();
        RebalanceCalendar.IsDue("monthly", monday, lastInJuly).ShouldBeTrue();
    }

    [Fact]
    public void Weekly_schedules_on_monday()
    {
        RebalanceCalendar.LastScheduledDate("weekly", Tuesday).ShouldBe(new DateTime(2026, 10, 26));
        RebalanceCalendar.LastScheduledDate("weekly", new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)).ShouldBe(new DateTime(2026, 10, 26));
    }
}
