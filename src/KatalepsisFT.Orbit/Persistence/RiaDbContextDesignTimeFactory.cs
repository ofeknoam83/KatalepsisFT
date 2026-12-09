// Adapted from Katalepsis Horizen.Ria/Persistence/RiaDbContextDesignTimeFactory.cs at commit 9847e4f (Postgres in place of MySQL).
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Npgsql;

namespace KatalepsisFT.Orbit.Persistence;

/// <summary>
/// Lets <c>dotnet ef migrations add X --project src/KatalepsisFT.Orbit --context RiaDbContext</c> run without a database.
/// The connection string is a placeholder; generating migrations never connects.
/// </summary>
public sealed class RiaDbContextDesignTimeFactory : IDesignTimeDbContextFactory<RiaDbContext>
{
    public RiaDbContext CreateDbContext(string[] args)
    {
        DbContextOptionsBuilder<RiaDbContext> options = new();
        RiaDbContext.Configure(options, NpgsqlDataSource.Create("Host=localhost;Database=design_time_only;Username=none;Password=none"));
        return new RiaDbContext(options.Options);
    }
}
