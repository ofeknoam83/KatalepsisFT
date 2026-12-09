// Copied from Katalepsis Horizen.Ria/Features/Common/BacktestResults.cs at commit 9847e4f.
using System.Text.Json;
using System.Text.Json.Nodes;
using KatalepsisFT.Orbit.Domain;

namespace KatalepsisFT.Orbit.Features.Common;

/// <summary>
/// Reads RiaBacktestRun.ResultJson (written by the backtest runner, design §6) tolerantly: unknown fields are kept,
/// missing ones are null, and a malformed document never breaks a listing.
/// </summary>
public static class BacktestResults
{
    public const int MaxSparklinePoints = 60;

    public static JsonObject? Parse(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(resultJson) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static JsonNode? Metrics(JsonObject? result) => result?["metrics"]?.DeepClone();

    public static BacktestHeadline Headline(RiaBacktestRun run, JsonObject? result)
    {
        JsonNode? metrics = result?["metrics"];
        return new BacktestHeadline(
            Number(metrics?["cagr"]),
            Number(metrics?["volatility"]),
            Number(metrics?["maxDrawdown"]),
            Number(metrics?["sharpe"]),
            run.IsApproximate || (result?["isApproximate"] is JsonValue v && v.TryGetValue(out bool b) && b),
            run.FinishedAt
        );
    }

    /// <summary>The first equity series (the model), downsampled to at most <see cref="MaxSparklinePoints"/> points.</summary>
    public static IReadOnlyList<decimal> Sparkline(JsonObject? result)
    {
        if (result?["equity"]?["series"] is not JsonArray { Count: > 0 } series || series[0]?["values"] is not JsonArray values)
        {
            return [];
        }

        List<decimal> points = values.Select(Number).Where(x => x is not null).Select(x => x!.Value).ToList();
        if (points.Count <= MaxSparklinePoints)
        {
            return points;
        }

        var sampled = new List<decimal>(MaxSparklinePoints);
        for (int i = 0; i < MaxSparklinePoints; i++)
        {
            int index = (int)Math.Round(i * (points.Count - 1) / (double)(MaxSparklinePoints - 1));
            sampled.Add(points[index]);
        }

        return sampled;
    }

    /// <summary>The <c>backtests/{id}</c> body: the stored result plus id, status and the row's own fields.</summary>
    /// <summary>A stored JSON object, or null when the text is not one.</summary>
    public static JsonObject? ParseObject(string? json) => Parse(json);

    public static JsonObject Detail(RiaBacktestRun run)
    {
        JsonObject body = Parse(run.ResultJson) ?? new JsonObject();
        body.Remove("id");
        body.Remove("status");
        var result = new JsonObject { ["id"] = run.Id, ["status"] = run.Status.ToString() };
        foreach (KeyValuePair<string, JsonNode?> property in body.ToList())
        {
            body.Remove(property.Key);
            result[property.Key] = property.Value;
        }

        result["isApproximate"] = run.IsApproximate || (result["isApproximate"] is JsonValue v && v.TryGetValue(out bool b) && b);
        result["engineVersion"] ??= run.EngineVersion;
        if (run.Error is not null)
        {
            result["error"] = run.Error;
        }

        result["modelVersionId"] = run.ModelVersionId;
        result["createdAt"] = run.CreatedAt;
        result["finishedAt"] = run.FinishedAt;
        return result;
    }

    private static decimal? Number(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue(out decimal d))
        {
            return d;
        }

        if (value.TryGetValue(out double x) && double.IsFinite(x))
        {
            return (decimal)x;
        }

        return value.TryGetValue(out JsonElement e) && e.ValueKind == JsonValueKind.Number && e.TryGetDecimal(out decimal ed)
            ? ed
            : null;
    }
}
