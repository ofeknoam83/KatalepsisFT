// Copied from Katalepsis Horizen.Ria/RiaJson.cs at commit 9847e4f.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KatalepsisFT.Orbit;

/// <summary>The one JSON convention of the module for every *Json column: camelCase, enums as strings.</summary>
public static class RiaJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// API responses: the same convention, but null members are written. The UI tells "no value" from "missing" with
    /// <c>=== null</c>; <see cref="Options"/> drops nulls and must stay as it is (definition hashes are computed over it).
    /// </summary>
    public static readonly JsonSerializerOptions ApiOptions = new(Options) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T Deserialize<T>(string json)
        where T : new() => string.IsNullOrWhiteSpace(json) ? new T() : JsonSerializer.Deserialize<T>(json, Options) ?? new T();
}

/// <summary>One line of RiaPositionSnapshot.HoldingsJson (a JSON array of these).</summary>
public sealed class HoldingLine
{
    /// <summary>Underlying asset ("BTC", "USDC").</summary>
    public string Asset { get; set; } = string.Empty;

    /// <summary>"Spot", "Perp" or "Option".</summary>
    public string Instrument { get; set; } = "Spot";

    /// <summary>Asset for spot/perps, instrument name for options.</summary>
    public string Symbol { get; set; } = string.Empty;

    /// <summary>Signed quantity in base units (negative = short perp / sold option).</summary>
    public decimal Quantity { get; set; }
    public decimal PriceUsd { get; set; }

    /// <summary>Spot: market value. Perp: signed notional. Option: signed market value.</summary>
    public decimal ValueUsd { get; set; }

    /// <summary>ValueUsd / NAV (signed for perps and options).</summary>
    public decimal Weight { get; set; }

    /// <summary>Model target weight at valuation time; null when the account follows no model.</summary>
    public decimal? TargetWeight { get; set; }
}

/// <summary>Content of RiaProposal.TargetsJson.</summary>
public sealed class ProposalTargets
{
    public decimal NavUsd { get; set; }
    public DateTime AsOf { get; set; }
    public Engine.TargetPortfolio Target { get; set; } = new();
    public List<HoldingLine> HoldingsBefore { get; set; } = new();

    /// <summary>Weight per asset (spot) after all orders fill, for the "before → after" column.</summary>
    public Dictionary<string, decimal> WeightsAfter { get; set; } = new();
    public decimal EstimatedCostBps { get; set; }

    /// <summary>
    /// Added here: which rules of the client the proposal was built under, as the moment they were last changed
    /// (null: never). Approval compares it with the account's rules of that moment, so a proposal that was being
    /// built while the rules changed cannot be approved, however the two were timed.
    /// </summary>
    public DateTime? RulesChangedAt { get; set; }

    /// <summary>Added here: for a tax-loss harvest, the lots it sells and what that is expected to realise.</summary>
    public Tax.HarvestPlan? Harvest { get; set; }
}
