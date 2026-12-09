// Copied from Katalepsis Horizen.Ria/Backtests/BacktestRunner.cs at commit 9847e4f.
using System.Text.Json;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Backtests;

/// <summary>
/// Runs one <see cref="RiaBacktestRun"/>: loads the model version (and the current versions of its base models for overlays),
/// parses <c>RequestJson</c>, loads history through <see cref="IHistoricalMarketData"/>, simulates with
/// <see cref="BacktestSimulator"/> and stores the report. Never throws for a bad run: it is marked Failed with the error.
/// Cancellation re-queues the run.
/// </summary>
public sealed class BacktestRunner(
    RiaDbContext db,
    IHistoricalMarketData marketData,
    BacktestSimulator simulator,
    ILogger<BacktestRunner> logger
) : IBacktestRunner
{
    private const int MaxBaseDepth = 5;
    private const int MaxErrorLength = 4000;
    private const decimal MaxInitialNavUsd = 1_000_000_000_000m;

    public async Task RunAsync(int backtestRunId, CancellationToken cancellationToken)
    {
        RiaBacktestRun? run = await db.BacktestRuns.FirstOrDefaultAsync(r => r.Id == backtestRunId, cancellationToken);
        if (run is null)
        {
            logger.LogWarning("RIA backtest {RunId} was not found.", backtestRunId);
            return;
        }

        if (run.Status is BacktestStatus.Completed or BacktestStatus.Failed)
        {
            logger.LogInformation("RIA backtest {RunId} is already {Status}; skipped.", backtestRunId, run.Status);
            return;
        }

        run.Status = BacktestStatus.Running;
        run.StartedAt ??= DateTime.UtcNow;
        run.EngineVersion = BacktestConstants.EngineVersion;
        await db.SaveChangesAsync(cancellationToken);

        try
        {
            BacktestReport report = await SimulateAsync(run, cancellationToken);
            run.ResultJson = RiaJson.Serialize(report);
            run.IsApproximate = report.IsApproximate;
            run.Status = BacktestStatus.Completed;
            run.Error = null;
            run.FinishedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation("RIA backtest {RunId} completed.", backtestRunId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            run.Status = BacktestStatus.Queued;
            run.StartedAt = null;
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "RIA backtest {RunId} failed.", backtestRunId);
            run.Status = BacktestStatus.Failed;
            run.ResultJson = null;
            run.IsApproximate = false;
            run.Error = Truncate(ex.Message);
            run.FinishedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task<BacktestReport> SimulateAsync(RiaBacktestRun run, CancellationToken cancellationToken)
    {
        RiaModelVersion version =
            await db.ModelVersions.AsNoTracking().Include(v => v.Model).FirstOrDefaultAsync(v => v.Id == run.ModelVersionId, cancellationToken)
            ?? throw new BacktestDataException($"Model version {run.ModelVersionId} was not found.");
        ModelDefinition definition = ParseDefinition(version.DefinitionJson, $"model version {version.Id}");
        BacktestRequest request = ParseRequest(run.RequestJson);
        Dictionary<string, ModelDefinition> bases = await LoadBaseDefinitionsAsync(db, definition, cancellationToken);

        // The market-data loader returns exactly start..end, so load the longest rolling window earlier as warm-up;
        // the simulator only starts trading at request.Start.
        int warmUpDays = DefinitionRequirements.For(definition, code => bases.GetValueOrDefault(code)).HistoryDays;
        DateTime loadFrom = request.Start.AddDays(-warmUpDays);
        HistoricalDataset data = await marketData.LoadAsync(definition, loadFrom, request.End, cancellationToken);
        foreach (ModelDefinition baseDefinition in bases.Values)
        {
            HistoricalDataset extra = await marketData.LoadAsync(baseDefinition, loadFrom, request.End, cancellationToken);
            data = HistoricalDatasetMerger.Merge(data, extra);
        }

        cancellationToken.ThrowIfCancellationRequested();
        BacktestSimulationResult result = simulator.Run(
            new BacktestSimulationInput
            {
                Definition = definition,
                BaseDefinitionResolver = code => bases.GetValueOrDefault(code),
                Data = data,
                Start = request.Start,
                End = request.End,
                InitialNavUsd = request.InitialNavUsd,
                Costs = BacktestCostModel.From(request),
                ModelName = version.Model?.Name is { Length: > 0 } name ? name : "Model",
            }
        );
        return result.ToReport();
    }

    /// <summary>Current approved definitions of every base model in the overlay chain, keyed by model code.</summary>
    internal static async Task<Dictionary<string, ModelDefinition>> LoadBaseDefinitionsAsync(
        RiaDbContext db,
        ModelDefinition definition,
        CancellationToken cancellationToken
    )
    {
        var bases = new Dictionary<string, ModelDefinition>(StringComparer.OrdinalIgnoreCase);
        string? code = definition.BaseModelCode;
        while (!string.IsNullOrWhiteSpace(code) && !bases.ContainsKey(code))
        {
            if (bases.Count >= MaxBaseDepth)
            {
                throw new BacktestDataException("The overlay chain of base models is too deep.");
            }

            string current = code;
            RiaModel? model = await db.Models.AsNoTracking().FirstOrDefaultAsync(m => m.Code == current, cancellationToken);
            if (model?.CurrentVersionId is not int versionId)
            {
                throw new BacktestDataException($"Base model '{current}' was not found or has no current version.");
            }

            string? json = await db
                .ModelVersions.AsNoTracking()
                .Where(v => v.Id == versionId)
                .Select(v => v.DefinitionJson)
                .FirstOrDefaultAsync(cancellationToken);
            if (json is null)
            {
                throw new BacktestDataException($"The current version of base model '{current}' was not found.");
            }

            ModelDefinition baseDefinition = ParseDefinition(json, $"base model '{current}'");
            bases[current] = baseDefinition;
            code = baseDefinition.BaseModelCode;
        }

        return bases;
    }

    private static ModelDefinition ParseDefinition(string json, string what)
    {
        try
        {
            return RiaJson.Deserialize<ModelDefinition>(json);
        }
        catch (JsonException ex)
        {
            throw new BacktestDataException($"The definition of {what} is not valid JSON: {ex.Message}");
        }
    }

    internal static BacktestRequest ParseRequest(string json)
    {
        BacktestRequest request;
        try
        {
            request = RiaJson.Deserialize<BacktestRequest>(json);
        }
        catch (JsonException ex)
        {
            throw new BacktestDataException($"The backtest request is not valid JSON: {ex.Message}");
        }

        if (request.Start == default || request.End == default)
        {
            throw new BacktestDataException("The backtest request needs a start and an end date.");
        }

        if (request.End.Date <= request.Start.Date)
        {
            throw new BacktestDataException("The backtest end date must be after the start date.");
        }

        if (request.InitialNavUsd <= 0m || request.InitialNavUsd > MaxInitialNavUsd)
        {
            throw new BacktestDataException("The initial NAV must be positive and at most 1 trillion USD.");
        }

        if (request.CostBpsPerSide is < 0m or > 1000m)
        {
            throw new BacktestDataException("The cost per side must be between 0 and 1000 bps.");
        }

        if (request.ImpactCoefficient is < 0m or > 100m || request.AssumedAdvUsd is <= 0m)
        {
            throw new BacktestDataException("The impact settings are out of range.");
        }

        return request;
    }

    private static string Truncate(string message) => message.Length <= MaxErrorLength ? message : message[..MaxErrorLength];
}

/// <summary>Aligns a second dataset (e.g. a base model's assets) on the first one's dates and adds the series it lacks.</summary>
public static class HistoricalDatasetMerger
{
    public static HistoricalDataset Merge(HistoricalDataset primary, HistoricalDataset extra)
    {
        if (primary.Dates.Count == 0)
        {
            return new HistoricalDataset
            {
                Dates = extra.Dates,
                Closes = extra.Closes,
                FundingAnnualized = extra.FundingAnnualized,
                VolatilityIndex = extra.VolatilityIndex,
                MarketCaps = extra.MarketCaps,
                MarketCapsAreApproximate = extra.MarketCapsAreApproximate,
                Notes = primary.Notes.Concat(extra.Notes).Distinct().ToList(),
            };
        }

        var position = new Dictionary<DateTime, int>();
        for (int k = 0; k < extra.Dates.Count; k++)
        {
            position.TryAdd(extra.Dates[k].Date, k);
        }

        return new HistoricalDataset
        {
            Dates = primary.Dates,
            Closes = MergeSeries(primary.Dates, primary.Closes, extra.Closes, position),
            FundingAnnualized = MergeSeries(primary.Dates, primary.FundingAnnualized, extra.FundingAnnualized, position),
            VolatilityIndex = MergeSeries(primary.Dates, primary.VolatilityIndex, extra.VolatilityIndex, position),
            MarketCaps = primary.MarketCaps.Count > 0 ? primary.MarketCaps : extra.MarketCaps,
            MarketCapsAreApproximate = primary.MarketCaps.Count > 0 ? primary.MarketCapsAreApproximate : extra.MarketCapsAreApproximate,
            Notes = primary.Notes.Concat(extra.Notes).Distinct().ToList(),
        };
    }

    private static Dictionary<string, decimal?[]> MergeSeries(
        IReadOnlyList<DateTime> dates,
        IReadOnlyDictionary<string, decimal?[]> primary,
        IReadOnlyDictionary<string, decimal?[]> extra,
        Dictionary<DateTime, int> position
    )
    {
        var merged = new Dictionary<string, decimal?[]>(primary, StringComparer.OrdinalIgnoreCase);
        foreach ((string key, decimal?[] values) in extra)
        {
            if (merged.ContainsKey(key))
            {
                continue;
            }

            var aligned = new decimal?[dates.Count];
            for (int i = 0; i < dates.Count; i++)
            {
                if (position.TryGetValue(dates[i].Date, out int k) && k < values.Length)
                {
                    aligned[i] = values[k];
                }
            }

            merged[key] = aligned;
        }

        return merged;
    }
}
