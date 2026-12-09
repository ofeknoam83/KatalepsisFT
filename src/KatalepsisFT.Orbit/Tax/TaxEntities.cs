using KatalepsisFT.Orbit.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace KatalepsisFT.Orbit.Tax;

// Written here, not copied: Katalepsis keeps one average cost per holding and no tax lots.

/// <summary>One purchase of a spot asset by an account: what was bought, when, at what cost, and how much of it is still held.</summary>
public class RiaTaxLot
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public string Asset { get; set; } = string.Empty;
    public DateTime AcquiredAt { get; set; }
    public decimal Quantity { get; set; }
    public decimal RemainingQuantity { get; set; }
    public decimal CostPerUnitUsd { get; set; }

    /// <summary>The fill that bought it; null for a lot the account started with.</summary>
    public int? FillId { get; set; }
}

/// <summary>What selling part of a lot made or lost.</summary>
public class RiaRealisedGain
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public string Asset { get; set; } = string.Empty;

    /// <summary>Null when something was sold that no lot accounts for; its cost is then taken as the sale price.</summary>
    public int? LotId { get; set; }
    public int FillId { get; set; }
    public int? ProposalId { get; set; }
    public decimal Quantity { get; set; }
    public DateTime AcquiredAt { get; set; }
    public DateTime DisposedAt { get; set; }
    public decimal ProceedsUsd { get; set; }
    public decimal CostUsd { get; set; }
    public decimal GainUsd { get; set; }

    /// <summary>Held for more than a year when sold.</summary>
    public bool LongTerm { get; set; }
}

/// <summary>An account's tax settings and how far its fills have been turned into lots. Absent means the defaults.</summary>
public class RiaTaxProfile
{
    public int AccountId { get; set; }

    /// <summary>Tax rate on gains held a year or less, 0..1.</summary>
    public decimal ShortTermRate { get; set; } = TaxDefaults.ShortTermRate;

    /// <summary>Tax rate on gains held longer than a year, 0..1.</summary>
    public decimal LongTermRate { get; set; } = TaxDefaults.LongTermRate;

    /// <summary>A lot is worth harvesting when its loss is at least this.</summary>
    public decimal HarvestThresholdUsd { get; set; } = TaxDefaults.HarvestThresholdUsd;

    /// <summary>The last fill already turned into lots and gains.</summary>
    public int LastFillId { get; set; }
}

public static class TaxDefaults
{
    /// <summary>Starting points an adviser changes per client: the top US federal rates on short- and long-term gains.</summary>
    public const decimal ShortTermRate = 0.37m;
    public const decimal LongTermRate = 0.20m;
    public const decimal HarvestThresholdUsd = 500m;

    /// <summary>Days after which a holding counts as long term.</summary>
    public const int LongTermDays = 365;
}

internal sealed class RiaTaxLotConfiguration : IEntityTypeConfiguration<RiaTaxLot>
{
    public void Configure(EntityTypeBuilder<RiaTaxLot> b)
    {
        b.ToTable("orbit_tax_lots");
        b.Property(x => x.Asset).HasMaxLength(32);
        b.Property(x => x.Quantity).Crypto();
        b.Property(x => x.RemainingQuantity).Crypto();
        b.Property(x => x.CostPerUnitUsd).Crypto();
        b.HasIndex(x => new { x.AccountId, x.Asset });
        b.HasIndex(x => x.FillId).IsUnique();
    }
}

internal sealed class RiaRealisedGainConfiguration : IEntityTypeConfiguration<RiaRealisedGain>
{
    public void Configure(EntityTypeBuilder<RiaRealisedGain> b)
    {
        b.ToTable("orbit_realised_gains");
        b.Property(x => x.Asset).HasMaxLength(32);
        b.Property(x => x.Quantity).Crypto();
        b.Property(x => x.ProceedsUsd).Usd();
        b.Property(x => x.CostUsd).Usd();
        b.Property(x => x.GainUsd).Usd();
        b.HasIndex(x => new { x.AccountId, x.DisposedAt });
        b.HasIndex(x => x.ProposalId);
        b.HasIndex(x => new { x.FillId, x.LotId }).IsUnique();
    }
}

internal sealed class RiaTaxProfileConfiguration : IEntityTypeConfiguration<RiaTaxProfile>
{
    public void Configure(EntityTypeBuilder<RiaTaxProfile> b)
    {
        b.ToTable("orbit_tax_profiles");
        b.HasKey(x => x.AccountId);
        b.Property(x => x.AccountId).ValueGeneratedNever();
        b.Property(x => x.ShortTermRate).Ratio();
        b.Property(x => x.LongTermRate).Ratio();
        b.Property(x => x.HarvestThresholdUsd).Usd();
    }
}
