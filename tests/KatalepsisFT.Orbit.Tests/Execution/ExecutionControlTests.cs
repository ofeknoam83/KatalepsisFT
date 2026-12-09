// Copied from Katalepsis Horizen.Ria.Tests/Execution/ExecutionControlTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

public sealed class ExecutionControlTests : IDisposable
{
    private const int Maker = 1;
    private const int Checker = 2;
    private readonly ExecutionFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private async Task RunAsync(Func<ExecutionControl, Task> action)
    {
        await using RiaDbContext db = _fixture.NewDb();
        await action(_fixture.Control(db));
    }

    private async Task<bool> IsHaltedAsync(int? accountId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        return await _fixture.Control(db).IsHaltedAsync(accountId, CancellationToken.None);
    }

    [Fact]
    public async Task Module_halt_halts_every_account_until_a_different_user_releases_it()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());

        await RunAsync(c => c.HaltAsync(HaltScope.Module, null, "exchange incident", Maker, CancellationToken.None));

        (await IsHaltedAsync(null)).ShouldBeTrue();
        (await IsHaltedAsync(accountId)).ShouldBeTrue();
        int haltId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            RiaHalt halt = await db.Halts.SingleAsync();
            halt.Scope.ShouldBe(HaltScope.Module);
            halt.Reason.ShouldBe("exchange incident");
            halt.CreatedByUserId.ShouldBe(Maker);
            haltId = halt.Id;
        }

        InvalidOperationException sameUser = await Should.ThrowAsync<InvalidOperationException>(
            () => RunAsync(c => c.ReleaseAsync(haltId, Maker, CancellationToken.None))
        );
        sameUser.Message.ShouldContain("different user");
        (await IsHaltedAsync(null)).ShouldBeTrue();

        await RunAsync(c => c.ReleaseAsync(haltId, Checker, CancellationToken.None));

        (await IsHaltedAsync(null)).ShouldBeFalse();
        (await IsHaltedAsync(accountId)).ShouldBeFalse();
        await using RiaDbContext read = _fixture.NewDb();
        RiaHalt released = await read.Halts.SingleAsync();
        released.ReleasedByUserId.ShouldBe(Checker);
        released.ReleasedAt.ShouldNotBeNull();
        (await read.AuditEvents.Select(a => a.Type).ToListAsync()).ShouldBe(["ModuleHalted", "ModuleHaltReleased"]);
    }

    [Fact]
    public async Task Halting_an_already_halted_module_adds_no_second_halt()
    {
        await RunAsync(c => c.HaltAsync(HaltScope.Module, null, "first", Maker, CancellationToken.None));
        await RunAsync(c => c.HaltAsync(HaltScope.Module, null, "second", Checker, CancellationToken.None));

        await using RiaDbContext db = _fixture.NewDb();
        (await db.Halts.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Account_halt_sets_the_account_flags_and_release_clears_them()
    {
        int accountId = _fixture.SeedAccount(ExecutionFixture.Balanced());
        int other = _fixture.SeedAccount(ExecutionFixture.Balanced());

        await RunAsync(c => c.HaltAsync(HaltScope.Account, accountId, "client called", Maker, CancellationToken.None));

        (await IsHaltedAsync(accountId)).ShouldBeTrue();
        (await IsHaltedAsync(other)).ShouldBeFalse();
        (await IsHaltedAsync(null)).ShouldBeFalse();
        int haltId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            RiaAccount account = await db.Accounts.SingleAsync(a => a.Id == accountId);
            account.IsHalted.ShouldBeTrue();
            account.HaltReason.ShouldBe("client called");
            haltId = (await db.Halts.SingleAsync(h => h.AccountId == accountId)).Id;
        }

        await Should.ThrowAsync<InvalidOperationException>(() => RunAsync(c => c.ReleaseAsync(haltId, Maker, CancellationToken.None)));
        await RunAsync(c => c.ReleaseAsync(haltId, Checker, CancellationToken.None));

        (await IsHaltedAsync(accountId)).ShouldBeFalse();
        await using RiaDbContext read = _fixture.NewDb();
        RiaAccount released = await read.Accounts.SingleAsync(a => a.Id == accountId);
        released.IsHalted.ShouldBeFalse();
        released.HaltReason.ShouldBeNull();
    }

    [Fact]
    public async Task A_released_halt_cannot_be_released_twice()
    {
        await RunAsync(c => c.HaltAsync(HaltScope.Module, null, "x", Maker, CancellationToken.None));
        int haltId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            haltId = (await db.Halts.SingleAsync()).Id;
        }

        await RunAsync(c => c.ReleaseAsync(haltId, Checker, CancellationToken.None));

        await Should.ThrowAsync<InvalidOperationException>(() => RunAsync(c => c.ReleaseAsync(haltId, 3, CancellationToken.None)));
    }

    [Fact]
    public async Task Halt_needs_a_reason_and_an_account_halt_needs_an_account()
    {
        await Should.ThrowAsync<ArgumentException>(() => RunAsync(c => c.HaltAsync(HaltScope.Module, null, " ", Maker, CancellationToken.None)));
        await Should.ThrowAsync<ArgumentException>(() => RunAsync(c => c.HaltAsync(HaltScope.Account, null, "x", Maker, CancellationToken.None)));
    }
}
