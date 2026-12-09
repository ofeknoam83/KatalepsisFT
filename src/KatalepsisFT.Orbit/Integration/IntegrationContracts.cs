// Copied from Katalepsis Horizen.Ria/Integration/IntegrationContracts.cs at commit 9847e4f.
namespace KatalepsisFT.Orbit.Integration;

// Integration/ is the ONLY folder allowed to touch the existing Katalepsis system (IDbContext, IMarketFactoryV2,
// IWalletHelper, CoinMarketCap client...). Everything here is read-only towards existing data: no SaveChanges,
// no Add/Update/Remove on existing DbSets. Enforced by KatalepsisFT.Orbit.Tests/Architecture/IsolationTests.

/// <summary>Read-only view of a wallet in the existing Wallets table.</summary>
public sealed record ExistingWalletInfo(
    int Id,
    string Name,
    int? MarketCode,
    string MarketName,
    string WalletType,
    bool IsDeleted,
    int? StrategyId,
    string? KeyPreview
);

public interface IExistingWalletReader
{
    /// <summary>Non-deleted wallets, optionally filtered by market codes.</summary>
    Task<IReadOnlyList<ExistingWalletInfo>> ListAsync(IReadOnlyCollection<int>? marketCodes, CancellationToken cancellationToken);

    Task<ExistingWalletInfo?> GetAsync(int walletId, CancellationToken cancellationToken);

    /// <summary>
    /// Name of the active use (bot, fix-balance operation, LP band) of the wallet in the existing system,
    /// or null when the wallet is free. Uses the existing GetActiveUsageAsync read-only.
    /// </summary>
    Task<string?> GetActiveUsageAsync(int walletId, CancellationToken cancellationToken);
}
