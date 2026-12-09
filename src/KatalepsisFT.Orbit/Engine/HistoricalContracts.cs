// Copied from Katalepsis Horizen.Ria/Engine/HistoricalContracts.cs at commit 9847e4f.
namespace KatalepsisFT.Orbit.Engine;

/// <summary>Daily history for a backtest, aligned on <see cref="Dates"/> (UTC days, oldest first).</summary>
public sealed class HistoricalDataset
{
    public IReadOnlyList<DateTime> Dates { get; init; } = Array.Empty<DateTime>();

    /// <summary>Daily USD close per asset; same length as <see cref="Dates"/>; null where the asset did not trade yet.</summary>
    public IReadOnlyDictionary<string, decimal?[]> Closes { get; init; } = new Dictionary<string, decimal?[]>();

    /// <summary>Daily perp funding per asset, annualised; null where unknown.</summary>
    public IReadOnlyDictionary<string, decimal?[]> FundingAnnualized { get; init; } = new Dictionary<string, decimal?[]>();

    /// <summary>Daily implied-volatility index per underlying (e.g. Deribit DVOL / 100); null where unknown.</summary>
    public IReadOnlyDictionary<string, decimal?[]> VolatilityIndex { get; init; } = new Dictionary<string, decimal?[]>();

    /// <summary>Market-cap rankings at reconstitution dates (index models). Empty when not available.</summary>
    public IReadOnlyList<(DateTime AsOf, IReadOnlyList<AssetMarketCap> Ranking)> MarketCaps { get; init; } =
        Array.Empty<(DateTime, IReadOnlyList<AssetMarketCap>)>();

    /// <summary>
    /// True when <see cref="MarketCaps"/> is not a history but today's ranking applied to the whole period (no historical
    /// market caps were available): index constituents are then approximate.
    /// </summary>
    public bool MarketCapsAreApproximate { get; init; }

    /// <summary>Notes about gaps and approximations, shown on the backtest report.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

/// <summary>Loads (and caches) the history a model definition needs for a backtest.</summary>
public interface IHistoricalMarketData
{
    Task<HistoricalDataset> LoadAsync(
        ModelDefinition definition,
        DateTime start,
        DateTime end,
        CancellationToken cancellationToken
    );
}
