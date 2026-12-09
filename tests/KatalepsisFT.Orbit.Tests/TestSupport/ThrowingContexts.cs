// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.Tax;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace KatalepsisFT.Orbit.Tests.TestSupport;

/// <summary>A context whose Nth save (or any save that looks at its change tracker and objects) throws, to cut an operation off part-way.</summary>
internal sealed class ThrowingContext(DbContextOptions<RiaDbContext> options) : RiaDbContext(options)
{
    private int _calls;

    /// <summary>Given the number of the save (from 1) and the change tracker; a non-null result is thrown.</summary>
    public Func<int, ChangeTracker, Exception?>? Failure { get; set; }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        Exception? failure = Failure?.Invoke(++_calls, ChangeTracker);
        return failure is null ? base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken) : Task.FromException<int>(failure);
    }
}

/// <summary>The same on the context that stores decimals as double (see <see cref="SqliteDecimalContext"/>).</summary>
internal sealed class ThrowingDecimalContext(DbContextOptions<RiaDbContext> options) : SqliteDecimalContext(options)
{
    private int _calls;

    public Func<int, ChangeTracker, Exception?>? Failure { get; set; }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        Exception? failure = Failure?.Invoke(++_calls, ChangeTracker);
        return failure is null ? base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken) : Task.FromException<int>(failure);
    }
}
