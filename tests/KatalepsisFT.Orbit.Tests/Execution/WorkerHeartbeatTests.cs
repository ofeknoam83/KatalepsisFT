// Copied from Katalepsis Horizen.Ria.Tests/Execution/WorkerHeartbeatTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution.Worker;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Execution;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

/// <summary>The worker's heartbeat row and how execution/status reports it (API and worker share only the Ria* tables).</summary>
public sealed class WorkerHeartbeatTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 10, 27, 9, 0, 0, DateTimeKind.Utc);

    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    private Task Beat(DateTime startedAt, DateTime now, string instance = "ip-10-0-1-23") =>
        new WorkerHeartbeatWriter(_t.Db).BeatAsync(WorkerHeartbeats.Executor, instance, "1.0.0", startedAt, now, default);

    private async Task<ExecutionStatusDto> Status() =>
        (await new GetExecutionStatusQueryHandler(_t.Db).Handle(new GetExecutionStatusQuery(), default))
            .ShouldBeOfType<ContentEvent<ExecutionStatusDto>>()
            .GetData();

    [Fact]
    public async Task First_beat_creates_the_row_and_later_beats_update_it()
    {
        await Beat(Start, Start);
        await Beat(Start, Start.AddSeconds(30));

        await using RiaDbContext db = _t.NewContext();
        RiaWorkerHeartbeat row = await db.WorkerHeartbeats.SingleAsync();
        row.Worker.ShouldBe(WorkerHeartbeats.Executor);
        row.StartedAt.ShouldBe(Start);
        row.LastSeenAt.ShouldBe(Start.AddSeconds(30));
    }

    [Fact]
    public async Task A_restarted_worker_overwrites_the_row_with_its_own_start()
    {
        await Beat(Start, Start, instance: "old-task");
        await Beat(Start.AddHours(1), Start.AddHours(1), instance: "new-task");

        await using RiaDbContext db = _t.NewContext();
        RiaWorkerHeartbeat row = await db.WorkerHeartbeats.SingleAsync();
        row.Instance.ShouldBe("new-task");
        row.StartedAt.ShouldBe(Start.AddHours(1));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(119, true)]
    [InlineData(120, true)]
    [InlineData(121, false)]
    public void Online_until_the_heartbeat_is_older_than_two_minutes(int secondsAgo, bool online) =>
        WorkerHeartbeats.IsOnline(Start.AddSeconds(-secondsAgo), Start).ShouldBe(online);

    [Fact]
    public void Never_seen_is_offline() => WorkerHeartbeats.IsOnline(null, Start).ShouldBeFalse();

    [Fact]
    public async Task Status_without_a_heartbeat_says_the_worker_is_offline()
    {
        ExecutionStatusDto status = await Status();

        status.WorkerLastSeenAt.ShouldBeNull();
        status.WorkerOnline.ShouldBeFalse();
        status.Worker.ShouldBeNull();
    }

    [Fact]
    public async Task Status_carries_the_instance_version_and_start_of_the_worker()
    {
        await Beat(Start, Start.AddSeconds(30), instance: "ip-10-0-1-23");

        WorkerStatusDto worker = (await Status()).Worker.ShouldNotBeNull();
        worker.Instance.ShouldBe("ip-10-0-1-23");
        worker.Version.ShouldBe("1.0.0");
        worker.StartedAt.ShouldBe(Start);
        worker.LastSeenAt.ShouldBe(Start.AddSeconds(30));
    }

    [Fact]
    public async Task Status_with_a_recent_heartbeat_says_the_worker_is_online()
    {
        DateTime seen = DateTime.UtcNow.AddSeconds(-10);
        await Beat(seen, seen);

        ExecutionStatusDto status = await Status();

        status.WorkerLastSeenAt.ShouldBe(seen);
        status.WorkerOnline.ShouldBeTrue();
    }

    [Fact]
    public async Task Status_with_a_stale_heartbeat_says_the_worker_is_offline()
    {
        DateTime seen = DateTime.UtcNow.AddMinutes(-10);
        await Beat(seen, seen);

        ExecutionStatusDto status = await Status();

        status.WorkerLastSeenAt.ShouldBe(seen);
        status.WorkerOnline.ShouldBeFalse();
    }

    [Fact]
    public void The_api_host_never_writes_heartbeats()
    {
        var services = new ServiceCollection();
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["RiaPlatform:Enabled"] = "true" })
            .Build();

        services.AddRiaPlatform(config);

        services.ShouldNotContain(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(RiaWorkerHeartbeatService));
        services.ShouldNotContain(d => d.ServiceType == typeof(WorkerHeartbeatWriter));
    }
}
