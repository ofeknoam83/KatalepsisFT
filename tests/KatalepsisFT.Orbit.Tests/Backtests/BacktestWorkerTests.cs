// Copied from Katalepsis Horizen.Ria.Tests/Backtests/BacktestWorkerTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Backtests;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Hosting;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using static KatalepsisFT.Orbit.Tests.Backtests.BacktestTestData;

namespace KatalepsisFT.Orbit.Tests.Backtests;

public sealed class BacktestWorkerTests : IDisposable
{
    private readonly RiaSqliteDatabase _database = new();
    private readonly IBacktestRunner _runner = Substitute.For<IBacktestRunner>();
    private readonly RiaRuntimeState _state = new();
    private readonly ServiceProvider _provider;
    private readonly int _versionId;

    public BacktestWorkerTests()
    {
        var services = new ServiceCollection();
        services.AddDbContext<RiaDbContext>(o => o.UseSqlite(_database.Connection));
        services.AddScoped(_ => _runner);
        _provider = services.BuildServiceProvider();
        _state.MarkReady();
        (_, _versionId) = _database.AddModel("btc-only", Static(("BTC", 1m)));
    }

    public void Dispose()
    {
        _provider.Dispose();
        _database.Dispose();
    }

    [Fact]
    public async Task Queued_runs_are_claimed_oldest_first_one_at_a_time()
    {
        int done = _database.AddRun(_versionId, "{}", BacktestStatus.Completed);
        int first = _database.AddRun(_versionId, "{}");
        int second = _database.AddRun(_versionId, "{}");
        var seen = new List<(int Id, BacktestStatus Status)>();
        _runner
            .RunAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                int id = ci.ArgAt<int>(0);
                seen.Add((id, _database.Run(id).Status));
                return Task.CompletedTask;
            });

        await Worker().PollOnceAsync(CancellationToken.None);

        seen.ShouldBe([(first, BacktestStatus.Running), (second, BacktestStatus.Running)]);
        _database.Run(first).StartedAt.ShouldNotBeNull();
        _database.Run(done).Status.ShouldBe(BacktestStatus.Completed);
    }

    [Fact]
    public async Task A_crashing_run_is_marked_failed_and_the_worker_keeps_going()
    {
        int crashing = _database.AddRun(_versionId, "{}");
        int next = _database.AddRun(_versionId, "{}");
        _runner.RunAsync(crashing, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("out of memory"));

        await Worker().PollOnceAsync(CancellationToken.None);

        RiaBacktestRun failed = _database.Run(crashing);
        failed.Status.ShouldBe(BacktestStatus.Failed);
        failed.Error.ShouldBe("out of memory");
        failed.FinishedAt.ShouldNotBeNull();
        await _runner.Received(1).RunAsync(next, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Runs_left_running_are_failed_at_the_next_poll_not_only_at_start()
    {
        int orphan = _database.AddRun(_versionId, "{}", BacktestStatus.Running);
        BacktestWorker worker = Worker();

        await worker.PollOnceAsync(CancellationToken.None);
        // A run whose Failed mark could not be written (database hiccup) is still Running at the next poll: nothing else
        // can be running with one sequential worker, so it is orphaned too.
        int later = _database.AddRun(_versionId, "{}", BacktestStatus.Running);
        await worker.PollOnceAsync(CancellationToken.None);

        _database.Run(orphan).Status.ShouldBe(BacktestStatus.Failed);
        _database.Run(orphan).Error.ShouldBe(BacktestWorker.InterruptedError);
        _database.Run(later).Status.ShouldBe(BacktestStatus.Failed);
    }

    [Fact]
    public async Task Nothing_runs_until_the_database_is_ready()
    {
        int queued = _database.AddRun(_versionId, "{}");
        var notReady = new RiaRuntimeState();

        // Changed from Katalepsis: ApplyMigrationsOnStartup defaults to false here (the deploy job migrates), and then the database is
        // assumed ready. The worker only waits for the runtime state when the host applies migrations itself, so ask for that.
        await Worker(notReady, applyMigrations: true).PollOnceAsync(CancellationToken.None);

        _database.Run(queued).Status.ShouldBe(BacktestStatus.Queued);
        await _runner.DidNotReceiveWithAnyArgs().RunAsync(default, default);
    }

    [Fact]
    public async Task Without_startup_migrations_the_database_is_assumed_ready_and_queued_runs_start()
    {
        // Written for Orbit: the default (ApplyMigrationsOnStartup = false) does not wait for RiaRuntimeState.
        int queued = _database.AddRun(_versionId, "{}");

        await Worker(new RiaRuntimeState()).PollOnceAsync(CancellationToken.None);

        _database.Run(queued).Status.ShouldNotBe(BacktestStatus.Queued);
    }

    [Fact]
    public async Task Hosted_loop_survives_failures_and_stops_cleanly()
    {
        int queued = _database.AddRun(_versionId, "{}");
        var called = new TaskCompletionSource();
        _runner
            .RunAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                called.TrySetResult();
                throw new InvalidOperationException("boom");
            });
        BacktestWorker worker = Worker();

        // Changed from Katalepsis. Started from the thread pool, as a host starts it: started from the test itself, the
        // worker's loop inherits xUnit's scheduler, which runs as many things at once as the machine has processors, and
        // on a two-processor build machine it queued behind other tests for longer than this test waits. The wait is
        // longer too, for the same machines.
        await Task.Run(() => worker.StartAsync(CancellationToken.None));
        await called.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await worker.StopAsync(CancellationToken.None);

        (await WaitForStatusAsync(queued, BacktestStatus.Failed)).ShouldBeTrue();
        worker.ExecuteTask.ShouldNotBeNull().IsFaulted.ShouldBeFalse();
    }

    [Fact]
    public void Runner_is_registered_everywhere_and_the_worker_only_in_the_worker_host()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ORBIT_ENABLED"] = "true" })
            .Build();
        var services = new ServiceCollection();

        services.AddRiaPlatform(config);

        services.ShouldContain(d => d.ServiceType == typeof(IBacktestRunner) && d.ImplementationType == typeof(BacktestRunner));
        services.ShouldContain(d => d.ServiceType == typeof(BacktestSimulator));
        services.ShouldNotContain(d => d.ImplementationType == typeof(BacktestWorker));

        services.AddRiaWorker(config);

        services.ShouldContain(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(BacktestWorker));
    }

    private BacktestWorker Worker(RiaRuntimeState? state = null, bool applyMigrations = false) =>
        new(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            state ?? _state,
            Options.Create(new RiaPlatformOptions { Enabled = true, ApplyMigrationsOnStartup = applyMigrations }),
            NullLogger<BacktestWorker>.Instance
        );

    private async Task<bool> WaitForStatusAsync(int id, BacktestStatus status)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (_database.Run(id).Status == status)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }
}
