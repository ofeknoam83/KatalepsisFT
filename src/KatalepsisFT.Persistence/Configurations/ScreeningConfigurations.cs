using KatalepsisFT.Domain.Connections;
using KatalepsisFT.Domain.Screening;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace KatalepsisFT.Persistence.Configurations;

internal sealed class ScreeningCheckConfiguration : IEntityTypeConfiguration<ScreeningCheck>
{
    public void Configure(EntityTypeBuilder<ScreeningCheck> check)
    {
        check.ToTable("screening_checks");
        check.Property(x => x.Subject).HasMaxLength(300);
        check.Property(x => x.Chain).HasMaxLength(40);
        check.Property(x => x.Reference).HasMaxLength(128);
        check.Property(x => x.Provider).HasMaxLength(60);
        check.Property(x => x.Summary).HasMaxLength(600);
        check.Property(x => x.RequestedBy).HasMaxLength(256);
        check.Property(x => x.AssigneeName).HasMaxLength(256);
        check.Property(x => x.ReviewedBy).HasMaxLength(256);
        check.Ignore(x => x.WaitsForReview);
        check.HasIndex(x => new { x.FundId, x.RequestedAt });
        check.HasIndex(x => new { x.FundId, x.State, x.Review });
        check.HasIndex(x => x.ConnectionId);
        // A wallet has one automatic check, which each later check updates. Two processes that both find none cannot both add one.
        check.HasIndex(x => x.ConnectionId, "ix_screening_checks_one_automatic_per_connection").IsUnique().HasFilter("automatic").HasDatabaseName("ix_screening_checks_one_automatic_per_connection");
        check.Property(x => x.Version).IsRowVersion();
        check.HasIndex(x => x.RescreenSince).HasFilter("rescreen_since IS NOT NULL");
        check.HasOne(x => x.Fund).WithMany().HasForeignKey(x => x.FundId).OnDelete(DeleteBehavior.Cascade);
        // The record of a check outlives the wallet connection it was made for.
        check.HasOne<VenueConnection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class ScreeningActionConfiguration : IEntityTypeConfiguration<ScreeningAction>
{
    public void Configure(EntityTypeBuilder<ScreeningAction> action)
    {
        action.ToTable("screening_actions");
        action.Property(x => x.UserName).HasMaxLength(256);
        action.Property(x => x.Note).HasMaxLength(2000);
        action.HasOne(x => x.Check).WithMany(x => x.Actions).HasForeignKey(x => x.CheckId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class SanctionedAddressConfiguration : IEntityTypeConfiguration<SanctionedAddress>
{
    public void Configure(EntityTypeBuilder<SanctionedAddress> address)
    {
        address.ToTable("sanctioned_addresses");
        address.Property(x => x.List).HasMaxLength(40);
        address.Property(x => x.Currency).HasMaxLength(20);
        address.Property(x => x.Address).HasMaxLength(128);
        address.Property(x => x.AddressKey).HasMaxLength(128);
        address.Property(x => x.EntityName).HasMaxLength(400);
        address.Property(x => x.Program).HasMaxLength(200);
        address.HasIndex(x => x.AddressKey);
        address.HasIndex(x => new { x.List, x.EntityId, x.Currency, x.AddressKey }).IsUnique();
    }
}

internal sealed class SanctionsListConfiguration : IEntityTypeConfiguration<SanctionsList>
{
    public void Configure(EntityTypeBuilder<SanctionsList> list)
    {
        list.ToTable("sanctions_lists");
        list.Property(x => x.Name).HasMaxLength(40);
        list.Property(x => x.Error).HasMaxLength(500);
        list.HasIndex(x => x.Name).IsUnique();
        list.Property(x => x.Version).IsRowVersion();
    }
}
