// Copied from Katalepsis Horizen.Ria.Tests/Features/BacktestHandlerTests.cs at commit 9847e4f.
using System.Text.Json.Nodes;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Features.Backtesting;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

/// <summary>Backtest feature handlers (design §3 and §6): POST queues a run, GET reads what the worker stored.</summary>
public class BacktestHandlerTests : IDisposable
{
    private static readonly DateTime Today = DateTime.UtcNow.Date;

    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    private Task<IRequestEvent> Queue(int modelId, BacktestInput input, int userId = 7) =>
        new QueueBacktestCommandHandler(_t.Db, TestUsers.Trader(userId)).Handle(new QueueBacktestCommand(modelId, input), default);

    private static BacktestInput Input(int days = 365, int? versionId = null, decimal? nav = null) =>
        new(versionId, Today.AddDays(-days), Today.AddDays(-1), nav);

    private RiaModelVersion Model(string code = "bt-model") => Seed.Model(_t.Db, code);

    private RiaBacktestRun Run(
        int versionId,
        BacktestStatus status,
        string? resultJson = null,
        string? error = null,
        bool approximate = false,
        string? engineVersion = null
    )
    {
        var run = new RiaBacktestRun
        {
            ModelVersionId = versionId,
            Status = status,
            RequestJson = "{}",
            ResultJson = resultJson,
            Error = error,
            IsApproximate = approximate,
            EngineVersion = engineVersion,
            CreatedAt = DateTime.UtcNow,
            CreatedByUserId = 1,
            FinishedAt = status is BacktestStatus.Completed or BacktestStatus.Failed ? DateTime.UtcNow : null,
        };
        _t.Db.BacktestRuns.Add(run);
        _t.Db.SaveChanges();
        return run;
    }

    private async Task<JsonObject> Detail(int id) =>
        (await new GetBacktestQueryHandler(_t.NewContext()).Handle(new GetBacktestQuery(id), default)).ShouldBeOfType<ContentEvent<JsonObject>>().GetData();

    private async Task<List<BacktestListItem>> List(int modelId) =>
        (await new GetModelBacktestsQueryHandler(_t.NewContext()).Handle(new GetModelBacktestsQuery(modelId), default))
            .ShouldBeOfType<ContentEvent<List<BacktestListItem>>>()
            .GetData();

    // ---------------------------------------------------------------- POST

    [Fact]
    public async Task Posting_a_backtest_creates_a_queued_run_with_the_request_json()
    {
        RiaModelVersion version = Model("core-x");
        DateTime start = Today.AddDays(-400);
        DateTime end = Today.AddDays(-10);

        IRequestEvent result = await Queue(version.ModelId, new BacktestInput(null, start.AddHours(13), end.AddHours(5), 2_500_000m), userId: 9);

        int id = result.ShouldBeOfType<ContentEvent<CreatedIdDto>>().GetData().Id;
        RiaBacktestRun run = await _t.NewContext().BacktestRuns.SingleAsync(r => r.Id == id);
        run.Status.ShouldBe(BacktestStatus.Queued);
        run.ModelVersionId.ShouldBe(version.Id);
        run.CreatedByUserId.ShouldBe(9);
        run.IsApproximate.ShouldBeFalse();
        run.StartedAt.ShouldBeNull();
        run.FinishedAt.ShouldBeNull();
        run.ResultJson.ShouldBeNull();
        run.Error.ShouldBeNull();

        run.RequestJson.ShouldContain("\"modelId\"", Case.Sensitive, "request json is camelCase (RiaJson)");
        BacktestRequestPayload payload = RiaJson.Deserialize<BacktestRequestPayload>(run.RequestJson);
        payload.ModelId.ShouldBe(version.ModelId);
        payload.ModelCode.ShouldBe("core-x");
        payload.ModelVersionId.ShouldBe(version.Id);
        payload.DefinitionHash.ShouldBe(version.DefinitionHash);
        payload.Start.ShouldBe(start);
        payload.End.ShouldBe(end);
        payload.InitialNavUsd.ShouldBe(2_500_000m);
        payload.Start.Kind.ShouldBe(DateTimeKind.Utc);
    }

    [Fact]
    public async Task Posting_without_an_initial_nav_uses_the_default_of_one_million()
    {
        RiaModelVersion version = Model();

        int id = (await Queue(version.ModelId, Input())).ShouldBeOfType<ContentEvent<CreatedIdDto>>().GetData().Id;

        RiaJson.Deserialize<BacktestRequestPayload>((await _t.NewContext().BacktestRuns.SingleAsync(r => r.Id == id)).RequestJson).InitialNavUsd.ShouldBe(1_000_000m);
    }

    [Fact]
    public async Task Posting_writes_a_BacktestQueued_audit_event_with_the_payload()
    {
        RiaModelVersion version = Model();

        int id = (await Queue(version.ModelId, Input(), userId: 4)).ShouldBeOfType<ContentEvent<CreatedIdDto>>().GetData().Id;

        RiaAuditEvent audit = await _t.NewContext().AuditEvents.SingleAsync(e => e.Type == "BacktestQueued");
        (audit.SubjectType, audit.SubjectId, audit.UserId).ShouldBe((AuditTypes.Backtest, id, 4));
        audit.PayloadJson.ShouldContain(version.DefinitionHash);
    }

    [Fact]
    public async Task Posting_with_a_version_id_backtests_that_version_instead_of_the_current_one()
    {
        RiaModelVersion v1 = Model("two-versions");
        RiaModelVersion v2 = SeedExtras.AddVersion(_t.Db, v1.ModelId, 2, 0.05m, makeCurrent: true);

        int current = (await Queue(v1.ModelId, Input())).ShouldBeOfType<ContentEvent<CreatedIdDto>>().GetData().Id;
        int explicitV1 = (await Queue(v1.ModelId, Input(versionId: v1.Id))).ShouldBeOfType<ContentEvent<CreatedIdDto>>().GetData().Id;

        await using RiaDbContext db = _t.NewContext();
        (await db.BacktestRuns.SingleAsync(r => r.Id == current)).ModelVersionId.ShouldBe(v2.Id);
        RiaBacktestRun run = await db.BacktestRuns.SingleAsync(r => r.Id == explicitV1);
        run.ModelVersionId.ShouldBe(v1.Id);
        RiaJson.Deserialize<BacktestRequestPayload>(run.RequestJson).DefinitionHash.ShouldBe(v1.DefinitionHash);
    }

    [Fact]
    public async Task Posting_a_version_of_another_model_is_invalid()
    {
        RiaModelVersion mine = Model("mine");
        RiaModelVersion other = Model("other");

        (await Queue(mine.ModelId, Input(versionId: other.Id))).ShouldBeOfType<InvalidEvent>();

        (await _t.NewContext().BacktestRuns.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Backtests_of_option_models_are_flagged_approximate()
    {
        var definition = new ModelDefinition
        {
            Weights = new() { ["BTC"] = 1m },
            Options = new OptionSleeve { Strategy = "covered_call", Underlying = "BTC", CallMoneyness = 1.1m, TenorDays = 30 },
        };
        RiaModelVersion version = Seed.Model(_t.Db, "options-model", definition);

        int id = (await Queue(version.ModelId, Input())).ShouldBeOfType<ContentEvent<CreatedIdDto>>().GetData().Id;

        (await _t.NewContext().BacktestRuns.SingleAsync(r => r.Id == id)).IsApproximate.ShouldBeTrue();
    }

    [Fact]
    public async Task Posting_for_an_unknown_model_is_not_found()
    {
        (await Queue(999, Input())).ShouldBeOfType<NotFoundEvent>();
    }

    [Fact]
    public async Task Posting_without_a_body_is_invalid()
    {
        Model();

        (await new QueueBacktestCommandHandler(_t.Db, TestUsers.Trader(1)).Handle(new QueueBacktestCommand(1, null!), default)).ShouldBeOfType<InvalidEvent>();
    }

    public static TheoryData<int, int, decimal?, bool> Periods =>
        new()
        {
            // start offset (days from today), end offset, initial nav, valid
            { -365, -1, null, true },
            { -31, -1, null, true },
            { -30, -1, null, false }, // shorter than 30 days
            { -365, 0, null, false }, // ends today: no completed close yet
            { -365, 1, null, false }, // ends in the future
            { -365, -365, null, false }, // end == start
            { -100, -200, null, false }, // end before start
            { -3800, -1, null, false }, // longer than the history loader accepts (3700 days including the warm-up)
            { -365, -1, 0m, false },
            { -365, -1, -5m, false },
            { -365, -1, 1_000_000_000m, true },
            { -365, -1, 1_000_000_001m, false },
            { -365, -1, 0.01m, true },
        };

    [Fact]
    public async Task The_period_is_checked_against_the_versions_own_warm_up()
    {
        ModelDefinition slow = TestCatalogue.Static(("BTC", 1m));
        slow.Rule = ModelRules.TrendMa;
        slow.Parameters["window"] = 900; // the longest window the validator accepts: 901 days of warm-up
        RiaModelVersion version = Seed.Model(_t.Db, "slow-trend", slow);

        IRequestEvent tooLong = await Queue(version.ModelId, Input(days: 3000)); // 3000 + 901 + 1 > 3700, although 3000 alone would pass
        IRequestEvent fits = await Queue(version.ModelId, Input(days: 2700));

        tooLong.ShouldBeOfType<InvalidEvent>().GetReason().ShouldNotBeNull().ShouldContain("warm-up");
        fits.ShouldBeOfType<ContentEvent<CreatedIdDto>>();
    }

    [Theory]
    [MemberData(nameof(Periods))]
    public async Task Posting_validates_period_and_initial_nav(int startOffset, int endOffset, decimal? nav, bool valid)
    {
        RiaModelVersion version = Model();

        IRequestEvent result = await Queue(version.ModelId, new BacktestInput(null, Today.AddDays(startOffset), Today.AddDays(endOffset), nav));

        if (valid)
        {
            result.ShouldBeOfType<ContentEvent<CreatedIdDto>>();
        }
        else
        {
            result.ShouldBeOfType<InvalidEvent>();
        }

        (await _t.NewContext().BacktestRuns.CountAsync()).ShouldBe(valid ? 1 : 0);
    }

    [Fact]
    public async Task Posting_before_the_earliest_supported_date_is_invalid()
    {
        RiaModelVersion version = Model();

        (await Queue(version.ModelId, new BacktestInput(null, new DateTime(2014, 12, 31), new DateTime(2015, 12, 31), null))).ShouldBeOfType<InvalidEvent>();
        (await Queue(version.ModelId, new BacktestInput(null, new DateTime(2015, 1, 1), new DateTime(2015, 12, 31), null))).ShouldBeOfType<ContentEvent<CreatedIdDto>>();
    }

    [Fact]
    public async Task A_model_can_have_at_most_five_runs_queued_or_running()
    {
        RiaModelVersion version = Model();
        for (int i = 0; i < 4; i++)
        {
            Run(version.Id, BacktestStatus.Queued);
        }

        Run(version.Id, BacktestStatus.Completed);
        Run(version.Id, BacktestStatus.Failed, error: "x");

        (await Queue(version.ModelId, Input())).ShouldBeOfType<ContentEvent<CreatedIdDto>>("4 pending + finished runs: room for one more");
        (await Queue(version.ModelId, Input())).ShouldBeOfType<ConflictEvent>("5 pending");
    }

    [Fact]
    public async Task The_queue_limit_is_per_model()
    {
        RiaModelVersion busy = Model("busy");
        RiaModelVersion idle = Model("idle");
        for (int i = 0; i < 5; i++)
        {
            Run(busy.Id, i % 2 == 0 ? BacktestStatus.Queued : BacktestStatus.Running);
        }

        (await Queue(busy.ModelId, Input())).ShouldBeOfType<ConflictEvent>();
        (await Queue(idle.ModelId, Input())).ShouldBeOfType<ContentEvent<CreatedIdDto>>();
    }

    // ---------------------------------------------------------------- GET detail

    private const string CompletedResult =
        """
        {
          "id": 999,
          "status": "Queued",
          "isApproximate": false,
          "engineVersion": "ria-engine-1",
          "notes": ["weekly rebalance"],
          "metrics": { "cagr": 0.41, "volatility": 0.52, "sharpe": 0.9, "sortino": 1.3, "maxDrawdown": -0.55, "calmar": 0.7, "turnover": 2.1, "costDrag": 0.004, "totalReturn": 3.2 },
          "benchmarks": [ { "name": "BTC", "metrics": { "cagr": 0.5 } } ],
          "equity": { "dates": ["2024-01-01", "2024-01-08"], "series": [ { "name": "Model", "values": [1000000, 1010000] } ] },
          "drawdown": { "dates": ["2024-01-01", "2024-01-08"], "series": [ { "name": "Model", "values": [0, -0.01] } ] }
        }
        """;

    [Fact]
    public async Task A_completed_run_returns_its_parsed_results_with_the_rows_own_id_and_status()
    {
        RiaModelVersion version = Model();
        RiaBacktestRun run = Run(version.Id, BacktestStatus.Completed, CompletedResult);

        JsonObject body = await Detail(run.Id);

        body["id"]!.GetValue<int>().ShouldBe(run.Id, "the stored id (999) is replaced by the row's id");
        body["status"]!.GetValue<string>().ShouldBe("Completed");
        body["engineVersion"]!.GetValue<string>().ShouldBe("ria-engine-1");
        body["isApproximate"]!.GetValue<bool>().ShouldBeFalse();
        body["metrics"]!["cagr"]!.GetValue<decimal>().ShouldBe(0.41m);
        body["metrics"]!["maxDrawdown"]!.GetValue<decimal>().ShouldBe(-0.55m);
        body["metrics"]!["totalReturn"]!.GetValue<decimal>().ShouldBe(3.2m);
        body["benchmarks"]!.AsArray().Count.ShouldBe(1);
        body["benchmarks"]![0]!["name"]!.GetValue<string>().ShouldBe("BTC");
        body["equity"]!["series"]![0]!["values"]!.AsArray().Count.ShouldBe(2);
        body["drawdown"]!["dates"]!.AsArray().Count.ShouldBe(2);
        body["notes"]![0]!.GetValue<string>().ShouldBe("weekly rebalance");
        body["modelVersionId"]!.GetValue<int>().ShouldBe(version.Id);
        body["finishedAt"].ShouldNotBeNull();
        body.ContainsKey("error").ShouldBeFalse();
    }

    [Fact]
    public async Task A_failed_run_shows_the_error_and_the_failed_status()
    {
        RiaModelVersion version = Model();
        RiaBacktestRun run = Run(version.Id, BacktestStatus.Failed, error: "No price history for LINK before 2019-01-01");

        JsonObject body = await Detail(run.Id);

        body["status"]!.GetValue<string>().ShouldBe("Failed");
        body["error"]!.GetValue<string>().ShouldBe("No price history for LINK before 2019-01-01");
        body.ContainsKey("metrics").ShouldBeFalse();
    }

    [Fact]
    public async Task A_queued_run_has_an_id_and_status_but_no_results()
    {
        RiaModelVersion version = Model();
        RiaBacktestRun run = Run(version.Id, BacktestStatus.Queued);

        JsonObject body = await Detail(run.Id);

        body["id"]!.GetValue<int>().ShouldBe(run.Id);
        body["status"]!.GetValue<string>().ShouldBe("Queued");
        body["isApproximate"]!.GetValue<bool>().ShouldBeFalse();
        body["finishedAt"].ShouldBeNull();
        body.ContainsKey("metrics").ShouldBeFalse();
        body.ContainsKey("error").ShouldBeFalse();
    }

    [Fact]
    public async Task The_approximate_flag_is_true_when_either_the_row_or_the_result_says_so()
    {
        RiaModelVersion version = Model();
        RiaBacktestRun fromRow = Run(version.Id, BacktestStatus.Completed, "{}", approximate: true);
        RiaBacktestRun fromResult = Run(version.Id, BacktestStatus.Completed, "{\"isApproximate\": true}");

        (await Detail(fromRow.Id))["isApproximate"]!.GetValue<bool>().ShouldBeTrue();
        (await Detail(fromResult.Id))["isApproximate"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task The_engine_version_falls_back_to_the_row_when_the_result_has_none()
    {
        RiaModelVersion version = Model();
        RiaBacktestRun run = Run(version.Id, BacktestStatus.Completed, "{\"metrics\":{}}", engineVersion: "row-engine");

        (await Detail(run.Id))["engineVersion"]!.GetValue<string>().ShouldBe("row-engine");
    }

    [Fact]
    public async Task A_malformed_result_does_not_break_the_detail()
    {
        RiaModelVersion version = Model();
        RiaBacktestRun run = Run(version.Id, BacktestStatus.Completed, "{ this is not json");

        JsonObject body = await Detail(run.Id);

        body["status"]!.GetValue<string>().ShouldBe("Completed");
        body.ContainsKey("metrics").ShouldBeFalse();
    }

    [Fact]
    public async Task The_detail_names_the_model_and_version_of_the_run_and_echoes_the_request()
    {
        RiaModelVersion version = Model("named-model");
        var run = new RiaBacktestRun
        {
            ModelVersionId = version.Id,
            Status = BacktestStatus.Queued,
            RequestJson = "{\"start\":\"2024-01-01\",\"end\":\"2024-12-31\",\"initialNavUsd\":250000}",
            CreatedAt = DateTime.UtcNow,
            CreatedByUserId = 1,
        };
        _t.Db.BacktestRuns.Add(run);
        _t.Db.SaveChanges();

        JsonObject body = await Detail(run.Id);

        body["modelId"]!.GetValue<int>().ShouldBe(version.ModelId);
        body["modelCode"]!.GetValue<string>().ShouldBe("named-model");
        body["modelName"]!.GetValue<string>().ShouldBe("named-model");
        body["version"]!.GetValue<int>().ShouldBe(1);
        body["request"]!["start"]!.GetValue<string>().ShouldBe("2024-01-01");
        body["request"]!["initialNavUsd"]!.GetValue<int>().ShouldBe(250000);
    }

    [Fact]
    public async Task An_unknown_backtest_is_not_found()
    {
        (await new GetBacktestQueryHandler(_t.Db).Handle(new GetBacktestQuery(404), default)).ShouldBeOfType<NotFoundEvent>();
    }

    // ---------------------------------------------------------------- GET list

    [Fact]
    public async Task The_model_list_returns_runs_newest_first_with_version_numbers_and_parsed_metrics()
    {
        RiaModelVersion v1 = Model("listed");
        RiaModelVersion v2 = SeedExtras.AddVersion(_t.Db, v1.ModelId, 2, 0.02m, makeCurrent: true);
        RiaBacktestRun older = Run(v1.Id, BacktestStatus.Completed, CompletedResult);
        RiaBacktestRun newer = Run(v2.Id, BacktestStatus.Queued);
        Run(Model("unrelated").Id, BacktestStatus.Completed, CompletedResult);

        List<BacktestListItem> items = await List(v1.ModelId);

        items.Select(i => i.Id).ShouldBe([newer.Id, older.Id]);
        items[0].Version.ShouldBe(2);
        items[0].VersionId.ShouldBe(v2.Id);
        items[0].Status.ShouldBe(BacktestStatus.Queued);
        items[0].Metrics.ShouldBeNull();
        items[1].Version.ShouldBe(1);
        items[1].Metrics!["cagr"]!.GetValue<decimal>().ShouldBe(0.41m);
        items[1].FinishedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task The_model_list_shows_the_error_of_a_failed_run_and_survives_a_malformed_result()
    {
        RiaModelVersion version = Model();
        Run(version.Id, BacktestStatus.Failed, error: "boom");
        Run(version.Id, BacktestStatus.Completed, "not json at all");

        List<BacktestListItem> items = await List(version.ModelId);

        items.Count.ShouldBe(2);
        items.Single(i => i.Status == BacktestStatus.Failed).Error.ShouldBe("boom");
        items.Single(i => i.Status == BacktestStatus.Completed).Metrics.ShouldBeNull();
    }

    [Fact]
    public async Task The_model_list_flags_approximate_runs()
    {
        RiaModelVersion version = Model();
        Run(version.Id, BacktestStatus.Completed, "{}", approximate: true);

        (await List(version.ModelId)).ShouldHaveSingleItem().IsApproximate.ShouldBeTrue();
    }

    [Fact]
    public async Task A_model_without_runs_has_an_empty_list_and_an_unknown_model_is_not_found()
    {
        RiaModelVersion version = Model();

        (await List(version.ModelId)).ShouldBeEmpty();
        (await new GetModelBacktestsQueryHandler(_t.Db).Handle(new GetModelBacktestsQuery(404), default)).ShouldBeOfType<NotFoundEvent>();
    }

    [Fact]
    public async Task The_model_list_is_capped_at_one_hundred_runs()
    {
        RiaModelVersion version = Model();
        for (int i = 0; i < 105; i++)
        {
            _t.Db.BacktestRuns.Add(
                new RiaBacktestRun { ModelVersionId = version.Id, Status = BacktestStatus.Completed, RequestJson = "{}", CreatedAt = DateTime.UtcNow, FinishedAt = DateTime.UtcNow }
            );
        }

        _t.Db.SaveChanges();

        List<BacktestListItem> items = await List(version.ModelId);

        items.Count.ShouldBe(100);
        items.Select(i => i.Id).ShouldBe(items.Select(i => i.Id).OrderByDescending(i => i));
    }

    [Fact]
    public async Task Queue_is_capped_across_all_models()
    {
        for (int i = 0; i < QueueBacktestCommandHandler.MaxQueuedOverall; i++)
        {
            Run(Model($"busy-{i}").Id, i % 2 == 0 ? BacktestStatus.Queued : BacktestStatus.Running);
        }

        RiaModelVersion fresh = Model("fresh-model");

        (await Queue(fresh.ModelId, Input())).ShouldBeOfType<ConflictEvent>();
    }
}
