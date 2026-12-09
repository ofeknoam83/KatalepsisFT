// Copied from Katalepsis Horizen.Ria.Tests/Execution/MarketSnapshotLoaderTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

public class MarketSnapshotLoaderTests
{
    [Fact]
    public async Task A_held_asset_without_a_listed_pair_does_not_leave_the_other_held_assets_unpriced()
    {
        IMarketSnapshotProvider provider = Substitute.For<IMarketSnapshotProvider>();
        provider
            .GetAsync(Arg.Any<ModelDefinition>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ModelDefinition d = ci.Arg<ModelDefinition>();
                if (d.Universe.Contains("LDBTC"))
                {
                    throw new InvalidOperationException("No Binance LDBTC/USDT price: the pair is not listed.");
                }

                var prices = new Dictionary<string, decimal> { ["USDC"] = 1m };
                foreach (string asset in d.Weights.Keys.Concat(d.Universe))
                {
                    prices[asset] = asset == "BTC" ? 50_000m : 2_500m;
                }

                return new MarketSnapshot { Prices = prices };
            });
        var loader = new MarketSnapshotLoader(provider, NullLogger<MarketSnapshotLoader>.Instance);
        var model = new ModelDefinition { Rule = ModelRules.Static, Weights = new Dictionary<string, decimal> { ["BTC"] = 1m } };

        MarketSnapshot snapshot = await loader.LoadAsync(model, [], ["BTC", "ETH", "LDBTC"], CancellationToken.None);

        snapshot.Prices["BTC"].ShouldBe(50_000m);
        snapshot.Prices["ETH"].ShouldBe(2_500m);
        snapshot.Prices.ContainsKey("LDBTC").ShouldBeFalse();
        // one batch for the model, one failed batch for the held assets, then one request per held asset
        await provider.Received(4).GetAsync(Arg.Any<ModelDefinition>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Merge_keeps_the_longer_close_series_per_asset()
    {
        var shortSeries = new MarketSnapshot
        {
            DailyCloses = new Dictionary<string, IReadOnlyList<decimal>> { ["BTC"] = [3m, 4m], ["SOL"] = [1m] },
        };
        var longSeries = new MarketSnapshot
        {
            DailyCloses = new Dictionary<string, IReadOnlyList<decimal>> { ["BTC"] = [1m, 2m, 3m, 4m], ["ETH"] = [5m] },
        };

        MarketSnapshot merged = MarketSnapshotLoader.Merge(shortSeries, longSeries);

        merged.DailyCloses["BTC"].ShouldBe([1m, 2m, 3m, 4m]);
        merged.DailyCloses["SOL"].ShouldBe([1m]);
        merged.DailyCloses["ETH"].ShouldBe([5m]);
        MarketSnapshotLoader.Merge(longSeries, shortSeries).DailyCloses["BTC"].ShouldBe([1m, 2m, 3m, 4m]);
    }
}
