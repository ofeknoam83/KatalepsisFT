// Copied from Katalepsis Horizen.Ria/Persistence/RiaDbContext.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Persistence;

/// <summary>
/// The RIA module's own context. It maps only Ria* tables and keeps its own migrations history table
/// (<see cref="MigrationsHistoryTable"/>), so its migrations never touch the existing DatabaseContext schema.
/// </summary>
public class RiaDbContext(DbContextOptions<RiaDbContext> options) : DbContext(options)
{
    public const string MigrationsHistoryTable = "__ef_migrations_history_orbit";

    /// <summary>Postgres on the given data source, snake_case names like the rest of the system, own migration history.</summary>
    public static void Configure(DbContextOptionsBuilder builder, Npgsql.NpgsqlDataSource dataSource) =>
        builder
            .UseNpgsql(
                dataSource,
                npgsql =>
                {
                    npgsql.MigrationsAssembly(typeof(RiaDbContext).Assembly.GetName().Name);
                    npgsql.MigrationsHistoryTable(MigrationsHistoryTable);
                    npgsql.CommandTimeout(60);
                }
            )
            .UseSnakeCaseNamingConvention()
            .ConfigureWarnings(warnings => warnings.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning));

    /// <summary>
    /// Postgres stores an instant and refuses a time that does not say it is UTC. Every time in Orbit is UTC, but some
    /// are built from a calendar day and carry no kind; they are marked UTC on the way in and on the way out.
    /// </summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcConverter>();
    }

    private sealed class UtcConverter()
        : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(v => AsUtc(v), v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcConverter()
        : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
            v => v.HasValue ? AsUtc(v.Value) : v,
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v
        );

    private static DateTime AsUtc(DateTime value) => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    public DbSet<RiaFirm> Firms => Set<RiaFirm>();
    public DbSet<RiaAccount> Accounts => Set<RiaAccount>();
    public DbSet<RiaAccountWallet> AccountWallets => Set<RiaAccountWallet>();
    public DbSet<RiaModel> Models => Set<RiaModel>();
    public DbSet<RiaModelVersion> ModelVersions => Set<RiaModelVersion>();
    public DbSet<RiaSubscription> Subscriptions => Set<RiaSubscription>();
    public DbSet<RiaApproval> Approvals => Set<RiaApproval>();
    public DbSet<RiaProposal> Proposals => Set<RiaProposal>();
    public DbSet<RiaProposalOrder> ProposalOrders => Set<RiaProposalOrder>();
    public DbSet<RiaOrder> Orders => Set<RiaOrder>();
    public DbSet<RiaFill> Fills => Set<RiaFill>();
    public DbSet<RiaPaperHolding> PaperHoldings => Set<RiaPaperHolding>();
    public DbSet<RiaPositionSnapshot> PositionSnapshots => Set<RiaPositionSnapshot>();
    public DbSet<RiaBacktestRun> BacktestRuns => Set<RiaBacktestRun>();
    public DbSet<RiaHalt> Halts => Set<RiaHalt>();
    public DbSet<RiaAuditEvent> AuditEvents => Set<RiaAuditEvent>();
    public DbSet<RiaWorkerHeartbeat> WorkerHeartbeats => Set<RiaWorkerHeartbeat>();

    // Added here: tax lots (see Tax/).
    public DbSet<Tax.RiaTaxLot> TaxLots => Set<Tax.RiaTaxLot>();
    public DbSet<Tax.RiaRealisedGain> RealisedGains => Set<Tax.RiaRealisedGain>();
    public DbSet<Tax.RiaTaxProfile> TaxProfiles => Set<Tax.RiaTaxProfile>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(RiaDbContext).Assembly);
    }
}
