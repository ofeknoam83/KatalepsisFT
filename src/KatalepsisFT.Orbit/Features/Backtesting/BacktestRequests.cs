// Copied from Katalepsis Horizen.Ria/Features/Backtesting/BacktestRequests.cs at commit 9847e4f.
using System.Text.Json.Nodes;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Backtests;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Integration.MarketData;
using KatalepsisFT.Orbit.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Features.Backtesting;

public sealed record BacktestInput(int? VersionId, DateTime Start, DateTime End, decimal? InitialNavUsd);

/// <summary>Content of RiaBacktestRun.RequestJson (read by the backtest runner).</summary>
public sealed class BacktestRequestPayload
{
    public int ModelId { get; set; }
    public string ModelCode { get; set; } = string.Empty;
    public int ModelVersionId { get; set; }
    public string DefinitionHash { get; set; } = string.Empty;
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public decimal InitialNavUsd { get; set; }
}

public sealed record BacktestListItem(
    int Id,
    int VersionId,
    int Version,
    BacktestStatus Status,
    bool IsApproximate,
    DateTime CreatedAt,
    DateTime? FinishedAt,
    JsonNode? Metrics,
    string? Error
);

/// <summary>Queues a run; the backtest worker (RiaExecutionWorker) picks Queued rows up.</summary>
public sealed record QueueBacktestCommand(int ModelId, BacktestInput Input) : IRequest<IRequestEvent>;

public sealed record GetModelBacktestsQuery(int ModelId) : IRequest<IRequestEvent>;

public sealed record GetBacktestQuery(int Id) : IRequest<IRequestEvent>;

internal sealed class QueueBacktestCommandHandler(RiaDbContext db, IUserAccessor user) : IRequestHandler<QueueBacktestCommand, IRequestEvent>
{
    public const decimal DefaultInitialNavUsd = 1_000_000m;
    public static readonly DateTime EarliestStart = new(2015, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public const int MaxQueuedPerModel = 5;
    public const int MaxQueuedOverall = 20;


    public async Task<IRequestEvent> Handle(QueueBacktestCommand request, CancellationToken ct)
    {
        BacktestInput? input = request.Input;
        if (input is null)
        {
            return new InvalidEvent("A request body is required.");
        }

        DateTime start = DateTime.SpecifyKind(input.Start.Date, DateTimeKind.Utc);
        DateTime end = DateTime.SpecifyKind(input.End.Date, DateTimeKind.Utc);
        decimal nav = input.InitialNavUsd ?? DefaultInitialNavUsd;
        if (start < EarliestStart || end >= DateTime.UtcNow.Date || end <= start)
        {
            // Today has no completed daily close yet: a run ending today would carry a forward-filled, flat last day.
            return new InvalidEvent($"The period must start on or after {EarliestStart:yyyy-MM-dd}, end before today, and end after it starts.");
        }

        if ((end - start).TotalDays < 30)
        {
            return new InvalidEvent("The period must be at least 30 days.");
        }

        if (nav is <= 0 or > 1_000_000_000m)
        {
            return new InvalidEvent("Initial NAV must be between 0 and 1,000,000,000 USD.");
        }

        RiaModel? model = await db.Models.AsNoTracking().Include(m => m.Versions).FirstOrDefaultAsync(m => m.Id == request.ModelId, ct);
        if (model is null)
        {
            return new NotFoundEvent();
        }

        RiaModelVersion? version = input.VersionId is { } versionId
            ? model.Versions.FirstOrDefault(v => v.Id == versionId)
            : RiaReadModel.DisplayVersion(model);
        if (version is null)
        {
            return new InvalidEvent("The version does not belong to this model.");
        }

        if (await WarmUpProblemAsync(version, start, end, ct) is { } warmUpProblem)
        {
            return new InvalidEvent(warmUpProblem);
        }

        List<int> versionIds = model.Versions.Select(v => v.Id).ToList();
        int pending = await db.BacktestRuns.CountAsync(
            r => versionIds.Contains(r.ModelVersionId) && (r.Status == BacktestStatus.Queued || r.Status == BacktestStatus.Running),
            ct
        );
        if (pending >= MaxQueuedPerModel)
        {
            return new ConflictEvent($"This model already has {pending} backtests queued or running.");
        }

        int pendingOverall = await db.BacktestRuns.CountAsync(
            r => r.Status == BacktestStatus.Queued || r.Status == BacktestStatus.Running,
            ct
        );
        if (pendingOverall >= MaxQueuedOverall)
        {
            return new ConflictEvent($"{pendingOverall} backtests are already queued or running; try again later.");
        }

        var payload = new BacktestRequestPayload
        {
            ModelId = model.Id,
            ModelCode = model.Code,
            ModelVersionId = version.Id,
            DefinitionHash = version.DefinitionHash,
            Start = start,
            End = end,
            InitialNavUsd = nav,
        };
        var run = new RiaBacktestRun
        {
            ModelVersionId = version.Id,
            Status = BacktestStatus.Queued,
            RequestJson = RiaJson.Serialize(payload),
            IsApproximate = ModelTraits.RequiresOptions(ModelTraits.Parse(version.DefinitionJson)),
            CreatedAt = DateTime.UtcNow,
            CreatedByUserId = user.UserId,
        };
        db.BacktestRuns.Add(run);
        await db.InTransactionAsync(
            async () =>
            {
                await db.SaveChangesAsync(ct);
                RiaAudit.Add(db, "BacktestQueued", AuditTypes.Backtest, run.Id, user.UserId, payload);
                await db.SaveChangesAsync(ct);
            },
            ct
        );
        return new ContentEvent<CreatedIdDto>(new CreatedIdDto(run.Id));
    }

    /// <summary>
    /// The runner loads the version's warm-up (its longest window, base models included) before the start, and the loader
    /// takes at most <see cref="HistoricalMarketDataLoader.MaxDays"/> days in all. Checked against the actual warm-up, since
    /// windows up to 900 days are valid and a fixed allowance would let the run fail later instead of refusing it here.
    /// </summary>
    private async Task<string?> WarmUpProblemAsync(RiaModelVersion version, DateTime start, DateTime end, CancellationToken ct)
    {
        ModelDefinition definition;
        Dictionary<string, ModelDefinition> bases;
        try
        {
            definition = RiaJson.Deserialize<ModelDefinition>(version.DefinitionJson);
            bases = await BacktestRunner.LoadBaseDefinitionsAsync(db, definition, ct);
        }
        catch (Exception ex) when (ex is BacktestDataException or System.Text.Json.JsonException)
        {
            return ex.Message;
        }

        int warmUpDays = DefinitionRequirements.For(definition, code => bases.GetValueOrDefault(code)).HistoryDays;
        int loadedDays = (int)(end - start).TotalDays + warmUpDays + 1;
        int maxPeriodDays = HistoricalMarketDataLoader.MaxDays - warmUpDays - 1;
        return loadedDays > HistoricalMarketDataLoader.MaxDays
            ? $"The period plus this version's {warmUpDays}-day warm-up spans {loadedDays} days of history; at most {HistoricalMarketDataLoader.MaxDays} can be loaded, so the period can be at most {maxPeriodDays} days."
            : null;
    }
}

internal sealed class GetModelBacktestsQueryHandler(RiaDbContext db) : IRequestHandler<GetModelBacktestsQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetModelBacktestsQuery request, CancellationToken ct)
    {
        Dictionary<int, int> versions = await db
            .ModelVersions.AsNoTracking()
            .Where(v => v.ModelId == request.ModelId)
            .ToDictionaryAsync(v => v.Id, v => v.Version, ct);
        if (versions.Count == 0 && !await db.Models.AnyAsync(m => m.Id == request.ModelId, ct))
        {
            return new NotFoundEvent();
        }

        List<int> ids = versions.Keys.ToList();
        List<RiaBacktestRun> runs = await db
            .BacktestRuns.AsNoTracking()
            .Where(r => ids.Contains(r.ModelVersionId))
            .OrderByDescending(r => r.Id)
            .Take(100)
            .ToListAsync(ct);
        List<BacktestListItem> items = runs
            .Select(r =>
            {
                JsonObject? result = BacktestResults.Parse(r.ResultJson);
                return new BacktestListItem(
                    r.Id,
                    r.ModelVersionId,
                    versions.GetValueOrDefault(r.ModelVersionId),
                    r.Status,
                    BacktestResults.Headline(r, result).IsApproximate,
                    r.CreatedAt,
                    r.FinishedAt,
                    BacktestResults.Metrics(result),
                    r.Error
                );
            })
            .ToList();
        return new ContentEvent<List<BacktestListItem>>(items);
    }
}

internal sealed class GetBacktestQueryHandler(RiaDbContext db) : IRequestHandler<GetBacktestQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetBacktestQuery request, CancellationToken ct)
    {
        RiaBacktestRun? run = await db.BacktestRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == request.Id, ct);
        if (run is null)
        {
            return new NotFoundEvent();
        }

        JsonObject body = BacktestResults.Detail(run);
        var version = await db
            .ModelVersions.AsNoTracking()
            .Where(v => v.Id == run.ModelVersionId)
            .Join(db.Models, v => v.ModelId, m => m.Id, (v, m) => new { m.Id, m.Code, m.Name, v.Version })
            .FirstOrDefaultAsync(ct);
        if (version is not null)
        {
            body["modelId"] = version.Id;
            body["modelCode"] = version.Code;
            body["modelName"] = version.Name;
            body["version"] = version.Version;
        }

        body["request"] = BacktestResults.ParseObject(run.RequestJson);
        return new ContentEvent<JsonObject>(body);
    }
}
