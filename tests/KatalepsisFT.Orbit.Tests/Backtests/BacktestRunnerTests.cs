// Copied from Katalepsis Horizen.Ria.Tests/Backtests/BacktestRunnerTests.cs at commit 9847e4f.
using System.Text.Json;
using KatalepsisFT.Orbit.Backtests;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using static KatalepsisFT.Orbit.Tests.Backtests.BacktestTestData;

namespace KatalepsisFT.Orbit.Tests.Backtests;

/// <summary>An in-memory SQLite RiaDbContext shared by the contexts of one test.</summary>
internal sealed class RiaSqliteDatabase : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public RiaSqliteDatabase()
    {
        _connection.Open();
        Options = new DbContextOptionsBuilder<RiaDbContext>().UseSqlite(_connection).Options;
        using RiaDbContext db = NewContext();
        db.Database.EnsureCreated();
    }

    public DbContextOptions<RiaDbContext> Options { get; }

    public SqliteConnection Connection => _connection;

    public RiaDbContext NewContext() => new(Options);

    public (int ModelId, int VersionId) AddModel(string code, ModelDefinition definition, bool current = true)
    {
        using RiaDbContext db = NewContext();
        var model = new RiaModel { Code = code, Name = $"Model {code}", Kind = ModelKind.Static, CreatedAt = Day0 };
        db.Models.Add(model);
        db.SaveChanges();
        var version = new RiaModelVersion
        {
            ModelId = model.Id,
            Version = 1,
            Status = ModelVersionStatus.Approved,
            DefinitionJson = RiaJson.Serialize(definition),
            CreatedAt = Day0,
        };
        db.ModelVersions.Add(version);
        db.SaveChanges();
        if (current)
        {
            model.CurrentVersionId = version.Id;
            db.SaveChanges();
        }

        return (model.Id, version.Id);
    }

    public int AddRun(int versionId, string requestJson, BacktestStatus status = BacktestStatus.Queued)
    {
        using RiaDbContext db = NewContext();
        var run = new RiaBacktestRun
        {
            ModelVersionId = versionId,
            Status = status,
            RequestJson = requestJson,
            CreatedAt = Day0,
            CreatedByUserId = 7,
        };
        db.BacktestRuns.Add(run);
        db.SaveChanges();
        return run.Id;
    }

    public RiaBacktestRun Run(int id)
    {
        using RiaDbContext db = NewContext();
        return db.BacktestRuns.AsNoTracking().Single(r => r.Id == id);
    }

    public void Dispose() => _connection.Dispose();
}

public sealed class BacktestRunnerTests : IDisposable
{
    private const string Request = """{ "start": "2024-01-01", "end": "2024-03-31", "initialNavUsd": 250000 }""";

    private readonly RiaSqliteDatabase _database = new();
    private readonly IHistoricalMarketData _marketData = Substitute.For<IHistoricalMarketData>();
    private readonly FakeEngine _engine = FakeEngine.Fixed(new() { ["BTC"] = 1m });

    public BacktestRunnerTests()
    {
        _marketData
            .LoadAsync(Arg.Any<ModelDefinition>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(Dataset(120, new() { ["BTC"] = RandomWalk(120, 40_000m, 1) }));
    }

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task Completed_run_stores_the_report_without_id_and_status()
    {
        (_, int versionId) = _database.AddModel("btc-only", Static(("BTC", 1m)));
        int runId = _database.AddRun(versionId, Request);

        await RunAsync(runId);

        RiaBacktestRun run = _database.Run(runId);
        run.Status.ShouldBe(BacktestStatus.Completed);
        run.Error.ShouldBeNull();
        run.EngineVersion.ShouldBe("ria-backtest 1.0");
        run.IsApproximate.ShouldBeFalse();
        run.StartedAt.ShouldNotBeNull();
        run.FinishedAt.ShouldNotBeNull();
        await _marketData.Received(1).LoadAsync(
            Arg.Is<ModelDefinition>(d => d.Weights["BTC"] == 1m),
            Arg.Is<DateTime>(d => d < new DateTime(2024, 1, 1)), // warm-up history before the requested start
            new DateTime(2024, 3, 31),
            Arg.Any<CancellationToken>()
        );

        using JsonDocument json = JsonDocument.Parse(run.ResultJson!);
        JsonElement root = json.RootElement;
        Names(root).ShouldBe(["isApproximate", "engineVersion", "notes", "metrics", "benchmarks", "equity", "drawdown", "error"], ignoreOrder: true);
        root.GetProperty("engineVersion").GetString().ShouldBe("ria-backtest 1.0");
        root.GetProperty("error").ValueKind.ShouldBe(JsonValueKind.Null);
        root.GetProperty("notes").ValueKind.ShouldBe(JsonValueKind.Array);
        Names(root.GetProperty("metrics"))
            .ShouldBe(["cagr", "volatility", "sharpe", "sortino", "maxDrawdown", "calmar", "turnover", "costDrag", "totalReturn"], ignoreOrder: true);
        JsonElement benchmark = root.GetProperty("benchmarks")[0];
        Names(benchmark).ShouldBe(["name", "metrics"], ignoreOrder: true);
        benchmark.GetProperty("name").GetString().ShouldBe("HODL BTC");
        foreach (string chart in new[] { "equity", "drawdown" })
        {
            JsonElement set = root.GetProperty(chart);
            Names(set).ShouldBe(["dates", "series"], ignoreOrder: true);
            set.GetProperty("dates")[0].GetString().ShouldBe("2024-01-01");
            set.GetProperty("dates")[set.GetProperty("dates").GetArrayLength() - 1].GetString().ShouldBe("2024-03-31");
            JsonElement series = set.GetProperty("series")[0];
            Names(series).ShouldBe(["name", "values"], ignoreOrder: true);
            series.GetProperty("name").GetString().ShouldBe("Model btc-only");
            series.GetProperty("values").GetArrayLength().ShouldBe(set.GetProperty("dates").GetArrayLength());
        }

        BacktestReport report = RiaJson.Deserialize<BacktestReport>(run.ResultJson!);
        report.Equity.Series[0].Values[0].ShouldBe(250_000m);
        report.Metrics.TotalReturn.ShouldNotBeNull();
    }

    [Fact]
    public async Task Failure_while_loading_history_marks_the_run_failed()
    {
        (_, int versionId) = _database.AddModel("btc-only", Static(("BTC", 1m)));
        int runId = _database.AddRun(versionId, Request);
        _marketData
            .LoadAsync(Arg.Any<ModelDefinition>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Binance klines unavailable"));

        await RunAsync(runId);

        RiaBacktestRun run = _database.Run(runId);
        run.Status.ShouldBe(BacktestStatus.Failed);
        run.Error.ShouldBe("Binance klines unavailable");
        run.ResultJson.ShouldBeNull();
        run.FinishedAt.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("""{ "start": "2024-03-01", "end": "2024-01-01", "initialNavUsd": 1000 }""", "end date must be after")]
    [InlineData("""{ "start": "2024-01-01", "end": "2024-03-01", "initialNavUsd": 0 }""", "initial NAV must be positive")]
    [InlineData("""{ "end": "2024-03-01" }""", "needs a start and an end")]
    [InlineData("""{ "start": "not a date" }""", "not valid JSON")]
    public async Task Invalid_requests_fail_with_a_clear_error(string request, string error)
    {
        (_, int versionId) = _database.AddModel("btc-only", Static(("BTC", 1m)));
        int runId = _database.AddRun(versionId, request);

        await RunAsync(runId);

        RiaBacktestRun run = _database.Run(runId);
        run.Status.ShouldBe(BacktestStatus.Failed);
        run.Error.ShouldNotBeNull().ShouldContain(error);
        await _marketData.DidNotReceiveWithAnyArgs().LoadAsync(default!, default, default, default);
    }

    [Fact]
    public async Task Missing_model_version_or_base_model_fails_the_run()
    {
        int orphan = _database.AddRun(versionId: 999, Request);
        var overlay = new ModelDefinition { Rule = ModelRules.Overlay, BaseModelCode = "does-not-exist" };
        (_, int overlayVersion) = _database.AddModel("overlay", overlay);
        int broken = _database.AddRun(overlayVersion, Request);

        await RunAsync(orphan);
        await RunAsync(broken);

        _database.Run(orphan).Error.ShouldBe("Model version 999 was not found.");
        _database.Run(broken).Error.ShouldBe("Base model 'does-not-exist' was not found or has no current version.");
    }

    [Fact]
    public async Task Overlay_uses_the_current_version_of_its_base_model()
    {
        ModelDefinition core = Static(("BTC", 0.5m), ("ETH", 0.5m));
        _database.AddModel("core-balanced", core);
        var overlay = new ModelDefinition
        {
            Rule = ModelRules.Overlay,
            BaseModelCode = "core-balanced",
            Options = new OptionSleeve { Strategy = "tail_hedge", Underlying = "BTC" },
        };
        (_, int versionId) = _database.AddModel("core-tail-hedge", overlay);
        int runId = _database.AddRun(versionId, Request);

        await RunAsync(runId);

        RiaBacktestRun run = _database.Run(runId);
        run.Status.ShouldBe(BacktestStatus.Completed, run.Error);
        run.IsApproximate.ShouldBeTrue("option sleeves are priced from the volatility index");
        ModelDefinition resolved = _engine.Calls[0].Resolver!("core-balanced").ShouldNotBeNull();
        resolved.Weights["ETH"].ShouldBe(0.5m);
        await _marketData.Received(2).LoadAsync(Arg.Any<ModelDefinition>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Finished_runs_are_not_run_again()
    {
        (_, int versionId) = _database.AddModel("btc-only", Static(("BTC", 1m)));
        int runId = _database.AddRun(versionId, Request, BacktestStatus.Completed);

        await RunAsync(runId);

        _database.Run(runId).Status.ShouldBe(BacktestStatus.Completed);
        _engine.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Cancellation_puts_the_run_back_in_the_queue()
    {
        (_, int versionId) = _database.AddModel("btc-only", Static(("BTC", 1m)));
        int runId = _database.AddRun(versionId, Request);
        using var cancellation = new CancellationTokenSource();
        _marketData
            .LoadAsync(Arg.Any<ModelDefinition>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns<Task<HistoricalDataset>>(_ =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });

        await Should.ThrowAsync<OperationCanceledException>(() => RunAsync(runId, cancellation.Token));

        RiaBacktestRun run = _database.Run(runId);
        run.Status.ShouldBe(BacktestStatus.Queued);
        run.StartedAt.ShouldBeNull();
    }

    [Theory]
    [InlineData("""{ "start": "2024-01-01T00:00:00Z", "end": "2024-02-01T00:00:00Z", "initialNavUsd": 5 }""")]
    [InlineData("""{ "versionId": 3, "start": "2024-01-01", "end": "2024-02-01", "initialNavUsd": 5, "costBpsPerSide": 25 }""")]
    public void Request_accepts_dates_and_date_times(string json)
    {
        BacktestRequest request = BacktestRunner.ParseRequest(json);

        request.Start.Date.ShouldBe(new DateTime(2024, 1, 1));
        request.End.Date.ShouldBe(new DateTime(2024, 2, 1));
        request.InitialNavUsd.ShouldBe(5m);
    }

    private async Task RunAsync(int runId, CancellationToken cancellationToken = default)
    {
        using RiaDbContext db = _database.NewContext();
        var runner = new BacktestRunner(db, _marketData, new BacktestSimulator(_engine), NullLogger<BacktestRunner>.Instance);
        await runner.RunAsync(runId, cancellationToken);
    }

    private static List<string> Names(JsonElement element) => element.EnumerateObject().Select(p => p.Name).ToList();
}
