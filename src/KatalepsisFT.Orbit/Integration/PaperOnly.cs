using KatalepsisFT.Orbit.Domain;

// Orbit trades on paper only in this system. Katalepsis links an account to wallets of its own Wallets table and
// sends testnet and live orders through its venue clients; neither exists here. These types keep the copied code
// compiling with the same names and answer "nothing is linked, no venue is offered".

namespace KatalepsisFT.Orbit.Integration.Wallets
{
    /// <summary>What a venue can be used for by an account. No venue is offered in this version.</summary>
    public sealed record VenueCapability(bool SupportsSpot, bool SupportsPerp, bool SupportsOptions, bool IsTestnet)
    {
        public bool Supports(WalletRole role) =>
            role switch
            {
                WalletRole.Spot => SupportsSpot,
                WalletRole.Perp => SupportsPerp,
                WalletRole.Options => SupportsOptions,
                _ => false,
            };
    }

    public static class VenueCapabilities
    {
        private static readonly VenueCapability None = new(false, false, false, false);

        public static VenueCapability For(int? marketCode) => None;

        public static bool IsTestnet(int? marketCode) => false;

        public static string MarketName(int? marketCode) => string.Empty;

        public static IReadOnlyList<int> MarketCodesFor(WalletRole role) => [];
    }

    /// <summary>There are no wallets to link: every question about one is answered with "none".</summary>
    public sealed class NoExistingWallets : IExistingWalletReader
    {
        public Task<IReadOnlyList<ExistingWalletInfo>> ListAsync(IReadOnlyCollection<int>? marketCodes, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ExistingWalletInfo>>([]);

        public Task<ExistingWalletInfo?> GetAsync(int walletId, CancellationToken cancellationToken) => Task.FromResult<ExistingWalletInfo?>(null);

        public Task<string?> GetActiveUsageAsync(int walletId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }
}

namespace KatalepsisFT.Orbit.Integration.Venues
{
    /// <summary>Said wherever something other than paper trading is asked for.</summary>
    public static class PaperOnly
    {
        public const string Reason = "Orbit trades on paper only in this version.";
    }
}
