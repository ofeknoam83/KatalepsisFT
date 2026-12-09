// Copied from Katalepsis Horizen.Ria.Tests/Backtests/HistoricalDatasetMergerTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Backtests;
using KatalepsisFT.Orbit.Engine;
using Shouldly;
using static KatalepsisFT.Orbit.Tests.Backtests.BacktestTestData;

namespace KatalepsisFT.Orbit.Tests.Backtests;

public class HistoricalDatasetMergerTests
{
    private static readonly IReadOnlyList<(DateTime AsOf, IReadOnlyList<AssetMarketCap> Ranking)> TodayRanking =
    [
        (Day0, new[] { new AssetMarketCap("BTC", 1_000_000_000_000m, 1, 0m, []), new AssetMarketCap("ETH", 400_000_000_000m, 2, 0m, []) }),
    ];

    [Fact]
    public void Merging_keeps_the_approximate_flag_of_the_market_caps_it_keeps()
    {
        HistoricalDataset overlay = Dataset(5, new() { ["BTC"] = Constant(5, 1m) });
        HistoricalDataset indexBase = Dataset(5, new() { ["ETH"] = Constant(5, 2m) }, caps: TodayRanking, approximateCaps: true);

        HistoricalDataset merged = HistoricalDatasetMerger.Merge(overlay, indexBase);

        merged.MarketCaps.ShouldBe(TodayRanking);
        merged.MarketCapsAreApproximate.ShouldBeTrue("the base model's ranking is today's, applied to the whole period");
        merged.Closes.Keys.ShouldBe(["BTC", "ETH"], ignoreOrder: true);
    }

    [Fact]
    public void The_primary_datasets_market_caps_win_with_their_own_flag()
    {
        HistoricalDataset primary = Dataset(5, new() { ["BTC"] = Constant(5, 1m) }, caps: TodayRanking, approximateCaps: false);
        HistoricalDataset extra = Dataset(5, new() { ["ETH"] = Constant(5, 2m) }, caps: TodayRanking, approximateCaps: true);

        HistoricalDatasetMerger.Merge(primary, extra).MarketCapsAreApproximate.ShouldBeFalse();
        HistoricalDatasetMerger.Merge(Dataset(0, new()), extra).MarketCapsAreApproximate.ShouldBeTrue("an empty primary takes the extra dataset as is");
    }
}
