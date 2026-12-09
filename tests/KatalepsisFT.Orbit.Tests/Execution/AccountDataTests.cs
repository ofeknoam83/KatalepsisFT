// Copied from Katalepsis Horizen.Ria.Tests/Execution/AccountDataTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

/// <summary>The asset universe read from a venue: what the module manages, never an unrelated deposit.</summary>
public sealed class AccountDataTests : IDisposable
{
    private readonly ExecutionFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task Universe_covers_past_models_traded_assets_and_targeted_holdings_but_not_a_deposit_that_reached_a_snapshot()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced(), ExecutionMode.Live, wallets: [ExecutionFixture.Link(7, RiaMarketCodes.Kucoin)]);
        await using RiaDbContext db = _fixture.NewDb();
        RiaAccount account = await db.Accounts.Include(a => a.Wallets).SingleAsync(a => a.Id == accountId);

        // an ended subscription to a model holding SOL: SOL stays managed so a rebalance can sell it
        var old = new RiaModel { Code = "old-sol", Name = "Old", CreatedAt = DateTime.UtcNow };
        db.Models.Add(old);
        await db.SaveChangesAsync();
        var oldVersion = new RiaModelVersion
        {
            ModelId = old.Id,
            Version = 1,
            Status = ModelVersionStatus.Retired,
            DefinitionJson = RiaJson.Serialize(new ModelDefinition { Rule = ModelRules.Static, Weights = new Dictionary<string, decimal> { ["SOL"] = 1m } }),
            CreatedAt = DateTime.UtcNow,
        };
        db.ModelVersions.Add(oldVersion);
        await db.SaveChangesAsync();
        db.Subscriptions.Add(
            new RiaSubscription { AccountId = accountId, ModelId = old.Id, ModelVersionId = oldVersion.Id, StartedAt = DateTime.UtcNow.AddDays(-30), EndedAt = DateTime.UtcNow.AddDays(-1) }
        );

        // the latest snapshot was written while the wallet-wide read was on: DOGE is an unrelated deposit (target 0),
        // LINK was held with a target (an in-kind deposit for an index constituent), AVAX a previous holding now sold
        db.PositionSnapshots.Add(
            new RiaPositionSnapshot
            {
                AccountId = accountId,
                AsOf = DateTime.UtcNow,
                NavUsd = 1_000m,
                Source = "Venue",
                HoldingsJson = RiaJson.Serialize(
                    new List<HoldingLine>
                    {
                        new() { Asset = "DOGE", Instrument = "Spot", Symbol = "DOGE", Quantity = 5000m, TargetWeight = 0m },
                        new() { Asset = "LINK", Instrument = "Spot", Symbol = "LINK", Quantity = 10m, TargetWeight = 0.1m },
                        new() { Asset = "AVAX", Instrument = "Spot", Symbol = "AVAX", Quantity = 0m, TargetWeight = 0.2m },
                        new() { Asset = "UNI", Instrument = "Spot", Symbol = "UNI", Quantity = 3m },
                    }
                ),
            }
        );
        await db.SaveChangesAsync();

        AccountAssetUniverse universe = await new AccountData(db).GetAssetUniverseAsync(account, CancellationToken.None);

        universe.Spot.ShouldBe(["USDT", "BTC", "ETH", "SOL", "LINK"], ignoreOrder: true);
        universe.Perp.ShouldBeEmpty();
    }
}
