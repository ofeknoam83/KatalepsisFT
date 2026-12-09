// Copied from Katalepsis Horizen.Ria.Tests/TestSupport/SeedExtras.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;

namespace KatalepsisFT.Orbit.Tests.TestSupport;

/// <summary>Additional row builders (subscriptions, snapshots, model versions) used by the feature tests.</summary>
public static class SeedExtras
{
    /// <summary>An approved, current model whose definition has the given rebalance band (weights BTC 50 / USDC 50).</summary>
    public static RiaModelVersion ModelWithBand(RiaDbContext db, string code, decimal band)
    {
        ModelDefinition definition = TestCatalogue.Static(("BTC", 0.5m), ("USDC", 0.5m));
        definition.Rebalance.Band = band;
        return Seed.Model(db, code, definition);
    }

    /// <summary>Adds a further approved version with another band to an existing model.</summary>
    public static RiaModelVersion AddVersion(RiaDbContext db, int modelId, int version, decimal band, bool makeCurrent)
    {
        ModelDefinition definition = TestCatalogue.Static(("BTC", 0.5m), ("USDC", 0.5m));
        definition.Rebalance.Band = band;
        string json = RiaJson.Serialize(definition);
        var row = new RiaModelVersion
        {
            ModelId = modelId,
            Version = version,
            Status = ModelVersionStatus.Approved,
            DefinitionJson = json,
            DefinitionHash = DefinitionHash.Compute(json),
            CreatedAt = DateTime.UtcNow,
            ApprovedAt = DateTime.UtcNow,
        };
        db.ModelVersions.Add(row);
        db.SaveChanges();
        if (makeCurrent)
        {
            db.Models.Single(m => m.Id == modelId).CurrentVersionId = row.Id;
            db.SaveChanges();
        }

        return row;
    }

    public static RiaSubscription Subscribe(RiaDbContext db, RiaAccount account, RiaModelVersion version, DateTime? endedAt = null)
    {
        var subscription = new RiaSubscription
        {
            AccountId = account.Id,
            ModelId = version.ModelId,
            ModelVersionId = version.Id,
            StartedAt = DateTime.UtcNow.AddDays(-30),
            EndedAt = endedAt,
        };
        db.Subscriptions.Add(subscription);
        db.SaveChanges();
        return subscription;
    }

    public static RiaPositionSnapshot Snapshot(RiaDbContext db, RiaAccount account, DateTime asOf, decimal navUsd, params HoldingLine[] lines)
    {
        var snapshot = new RiaPositionSnapshot
        {
            AccountId = account.Id,
            AsOf = asOf,
            NavUsd = navUsd,
            HoldingsJson = RiaJson.Serialize(lines),
            Source = "Test",
        };
        db.PositionSnapshots.Add(snapshot);
        db.SaveChanges();
        return snapshot;
    }

    public static HoldingLine Line(string asset, decimal weight, decimal? target, decimal navUsd = 100_000m) =>
        new()
        {
            Asset = asset,
            Instrument = "Spot",
            Symbol = asset,
            Quantity = weight * navUsd,
            PriceUsd = 1m,
            ValueUsd = weight * navUsd,
            Weight = weight,
            TargetWeight = target,
        };
}
