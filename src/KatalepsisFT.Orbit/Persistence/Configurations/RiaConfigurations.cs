// Copied from Katalepsis Horizen.Ria/Persistence/Configurations/RiaConfigurations.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace KatalepsisFT.Orbit.Persistence.Configurations;

// Table names are all prefixed "Ria". Crypto quantities and prices use decimal(28,10) so tiny-priced tokens and
// large quantities both fit; USD amounts use decimal(18,2); weights and bps use decimal(18,8).

internal static class Precision
{
    public static PropertyBuilder<decimal> Crypto(this PropertyBuilder<decimal> p) => p.HasPrecision(28, 10);

    public static PropertyBuilder<decimal?> Crypto(this PropertyBuilder<decimal?> p) => p.HasPrecision(28, 10);

    public static PropertyBuilder<decimal> Usd(this PropertyBuilder<decimal> p) => p.HasPrecision(18, 2);

    public static PropertyBuilder<decimal> Ratio(this PropertyBuilder<decimal> p) => p.HasPrecision(18, 8);
}

internal sealed class RiaFirmConfiguration : IEntityTypeConfiguration<RiaFirm>
{
    public void Configure(EntityTypeBuilder<RiaFirm> b)
    {
        b.ToTable("orbit_firms");
        b.Property(x => x.Name).HasMaxLength(200).IsRequired();
        b.Property(x => x.LegalName).HasMaxLength(256);
        b.Property(x => x.CrdNumber).HasMaxLength(32);
        b.Property(x => x.ContactName).HasMaxLength(200);
        b.Property(x => x.ContactEmail).HasMaxLength(256);
        b.Property(x => x.PlatformFeeBps).Ratio();
        b.Property(x => x.PolicyJson).HasColumnType("text");
        b.HasIndex(x => x.Name);
    }
}

internal sealed class RiaAccountConfiguration : IEntityTypeConfiguration<RiaAccount>
{
    public void Configure(EntityTypeBuilder<RiaAccount> b)
    {
        b.ToTable("orbit_accounts");
        b.Property(x => x.Name).HasMaxLength(200).IsRequired();
        b.Property(x => x.Custodian).HasMaxLength(128);
        b.Property(x => x.RestrictionsJson).HasColumnType("text");
        b.Property(x => x.CashAsset).HasMaxLength(16);
        b.Property(x => x.MaxOrderUsd).Usd();
        b.Property(x => x.MaxDailyNotionalUsd).Usd();
        b.Property(x => x.HaltReason).HasMaxLength(512);
        b.HasOne(x => x.Firm).WithMany(x => x.Accounts).HasForeignKey(x => x.FirmId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.FirmId);
    }
}

internal sealed class RiaAccountWalletConfiguration : IEntityTypeConfiguration<RiaAccountWallet>
{
    public void Configure(EntityTypeBuilder<RiaAccountWallet> b)
    {
        b.ToTable("orbit_account_wallets");
        b.Property(x => x.WalletName).HasMaxLength(256);
        b.HasOne(x => x.Account).WithMany(x => x.Wallets).HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Cascade);

        // WalletId points at the existing Wallets table by value only (no FK, by design).
        b.HasIndex(x => x.WalletId);
        b.HasIndex(x => new { x.AccountId, x.Role, x.IsActive });
    }
}

internal sealed class RiaModelConfiguration : IEntityTypeConfiguration<RiaModel>
{
    public void Configure(EntityTypeBuilder<RiaModel> b)
    {
        b.ToTable("orbit_models");
        b.Property(x => x.Code).HasMaxLength(64).IsRequired();
        b.Property(x => x.Name).HasMaxLength(200).IsRequired();
        b.Property(x => x.Description).HasMaxLength(2000);
        b.HasIndex(x => x.Code).IsUnique();
    }
}

internal sealed class RiaModelVersionConfiguration : IEntityTypeConfiguration<RiaModelVersion>
{
    public void Configure(EntityTypeBuilder<RiaModelVersion> b)
    {
        b.ToTable("orbit_model_versions");
        b.Property(x => x.DefinitionJson).HasColumnType("text");
        b.Property(x => x.DefinitionHash).HasMaxLength(64);
        b.Property(x => x.ChangeNote).HasMaxLength(1000);
        b.HasOne(x => x.Model).WithMany(x => x.Versions).HasForeignKey(x => x.ModelId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.ModelId, x.Version }).IsUnique();
    }
}

internal sealed class RiaSubscriptionConfiguration : IEntityTypeConfiguration<RiaSubscription>
{
    public void Configure(EntityTypeBuilder<RiaSubscription> b)
    {
        b.ToTable("orbit_subscriptions");
        b.HasOne(x => x.Account).WithMany(x => x.Subscriptions).HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.AccountId, x.EndedAt });
        b.HasIndex(x => x.ModelId);
    }
}

internal sealed class RiaApprovalConfiguration : IEntityTypeConfiguration<RiaApproval>
{
    public void Configure(EntityTypeBuilder<RiaApproval> b)
    {
        b.ToTable("orbit_approvals");
        b.Property(x => x.UserName).HasMaxLength(256);
        b.Property(x => x.Comment).HasMaxLength(1000);
        b.HasIndex(x => new { x.Subject, x.SubjectId });
    }
}

internal sealed class RiaProposalConfiguration : IEntityTypeConfiguration<RiaProposal>
{
    public void Configure(EntityTypeBuilder<RiaProposal> b)
    {
        b.ToTable("orbit_proposals");
        b.Property(x => x.NavUsd).Usd();
        b.Property(x => x.TargetsJson).HasColumnType("text");
        b.Property(x => x.ChecksJson).HasColumnType("text");
        b.Property(x => x.Error).HasMaxLength(2000);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasOne(x => x.Account).WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.Status, x.Mode });
        b.HasIndex(x => x.AccountId);
    }
}

internal sealed class RiaProposalOrderConfiguration : IEntityTypeConfiguration<RiaProposalOrder>
{
    public void Configure(EntityTypeBuilder<RiaProposalOrder> b)
    {
        b.ToTable("orbit_proposal_orders");
        b.Property(x => x.Symbol).HasMaxLength(64);
        b.Property(x => x.BaseAsset).HasMaxLength(32);
        b.Property(x => x.QuoteAsset).HasMaxLength(32);
        b.Property(x => x.Quantity).Crypto();
        b.Property(x => x.ReferencePrice).Crypto();
        b.Property(x => x.NotionalUsd).Usd();
        b.Property(x => x.Strike).Crypto();
        b.Property(x => x.FilledQuantity).Crypto();
        b.Property(x => x.AveragePrice).Crypto();
        b.Property(x => x.FeesUsd).Usd();
        b.Property(x => x.Error).HasMaxLength(2000);
        b.Property(x => x.LimitPrice).Crypto();
        b.Property(x => x.SliceMinQuantity).Crypto();
        b.Property(x => x.SliceMaxQuantity).Crypto();
        b.Property(x => x.PausePrice).Crypto();
        b.Property(x => x.MaxPriceDeviation).HasPrecision(18, 8);
        b.HasOne(x => x.Proposal).WithMany(x => x.Orders).HasForeignKey(x => x.ProposalId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class RiaOrderConfiguration : IEntityTypeConfiguration<RiaOrder>
{
    public void Configure(EntityTypeBuilder<RiaOrder> b)
    {
        b.ToTable("orbit_orders");
        b.Property(x => x.ClientOrderId).HasMaxLength(64).IsRequired();
        b.Property(x => x.VenueOrderId).HasMaxLength(128);
        b.Property(x => x.Quantity).Crypto();
        b.Property(x => x.LimitPrice).Crypto();
        b.Property(x => x.FilledQuantity).Crypto();
        b.Property(x => x.AveragePrice).Crypto();
        b.Property(x => x.Fee).Crypto();
        b.Property(x => x.FeeAsset).HasMaxLength(32);
        b.Property(x => x.Error).HasMaxLength(2000);
        b.HasOne(x => x.ProposalOrder).WithMany(x => x.ChildOrders).HasForeignKey(x => x.ProposalOrderId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => x.ClientOrderId).IsUnique();
        b.HasIndex(x => x.Status);
    }
}

internal sealed class RiaFillConfiguration : IEntityTypeConfiguration<RiaFill>
{
    public void Configure(EntityTypeBuilder<RiaFill> b)
    {
        b.ToTable("orbit_fills");
        b.Property(x => x.Quantity).Crypto();
        b.Property(x => x.Price).Crypto();
        b.Property(x => x.Fee).Crypto();
        b.Property(x => x.FeeAsset).HasMaxLength(32);
        b.Property(x => x.VenueTradeId).HasMaxLength(128);
        b.HasOne(x => x.Order).WithMany(x => x.Fills).HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class RiaPaperHoldingConfiguration : IEntityTypeConfiguration<RiaPaperHolding>
{
    public void Configure(EntityTypeBuilder<RiaPaperHolding> b)
    {
        b.ToTable("orbit_paper_holdings");
        b.Property(x => x.Symbol).HasMaxLength(64).IsRequired();
        b.Property(x => x.Quantity).Crypto();
        b.Property(x => x.AverageCost).Crypto();
        b.HasIndex(x => new { x.AccountId, x.Instrument, x.Symbol }).IsUnique();
    }
}

internal sealed class RiaPositionSnapshotConfiguration : IEntityTypeConfiguration<RiaPositionSnapshot>
{
    public void Configure(EntityTypeBuilder<RiaPositionSnapshot> b)
    {
        b.ToTable("orbit_position_snapshots");
        b.Property(x => x.NavUsd).Usd();
        b.Property(x => x.HoldingsJson).HasColumnType("text");
        b.Property(x => x.Source).HasMaxLength(16);
        b.HasIndex(x => new { x.AccountId, x.AsOf });
    }
}

internal sealed class RiaBacktestRunConfiguration : IEntityTypeConfiguration<RiaBacktestRun>
{
    public void Configure(EntityTypeBuilder<RiaBacktestRun> b)
    {
        b.ToTable("orbit_backtest_runs");
        b.Property(x => x.RequestJson).HasColumnType("text");
        b.Property(x => x.ResultJson).HasColumnType("text");
        b.Property(x => x.ArtifactKey).HasMaxLength(512);
        b.Property(x => x.EngineVersion).HasMaxLength(32);
        b.Property(x => x.Error).HasMaxLength(4000);
        b.HasIndex(x => new { x.ModelVersionId, x.Status });
    }
}

internal sealed class RiaHaltConfiguration : IEntityTypeConfiguration<RiaHalt>
{
    public void Configure(EntityTypeBuilder<RiaHalt> b)
    {
        b.ToTable("orbit_halts");
        b.Property(x => x.Reason).HasMaxLength(1000);
        b.HasIndex(x => new { x.Scope, x.AccountId, x.ReleasedAt });
    }
}

internal sealed class RiaAuditEventConfiguration : IEntityTypeConfiguration<RiaAuditEvent>
{
    public void Configure(EntityTypeBuilder<RiaAuditEvent> b)
    {
        b.ToTable("orbit_audit_events");
        b.Property(x => x.Type).HasMaxLength(64);
        b.Property(x => x.SubjectType).HasMaxLength(64);
        b.Property(x => x.PayloadJson).HasColumnType("text");
        b.HasIndex(x => new { x.SubjectType, x.SubjectId });
    }
}

internal sealed class RiaWorkerHeartbeatConfiguration : IEntityTypeConfiguration<RiaWorkerHeartbeat>
{
    public void Configure(EntityTypeBuilder<RiaWorkerHeartbeat> b)
    {
        b.ToTable("orbit_worker_heartbeats");
        b.HasKey(x => x.Worker);
        b.Property(x => x.Worker).HasMaxLength(64);
        b.Property(x => x.Instance).HasMaxLength(128);
        b.Property(x => x.Version).HasMaxLength(64);
    }
}
