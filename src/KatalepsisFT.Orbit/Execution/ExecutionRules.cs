// Copied from Katalepsis Horizen.Ria/Execution/ExecutionRules.cs at commit 9847e4f.
using System.Globalization;
using KatalepsisFT.Orbit.Domain;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>Venue rules per execution mode (design §1.7). Market codes are the existing <c>Domain.Enums.MarketCode</c> values.</summary>
public static class RiaMarketCodes
{
    public const int Binance = 0;
    public const int CoinbasePrime = 1;
    public const int Kucoin = 3;
    public const int CoinbasePro = 6;
    public const int BinanceTestnet = 7;
    public const int Okx = 8;
    public const int OkxDemo = 9;
    public const int Bybit = 10;
    public const int BybitDemo = 11;
    public const int Deribit = 12;
    public const int BybitTestnet = 13;
    public const int DeribitTestnet = 14;
    public const int CoinbaseExchange = 15;

    /// <summary>The only market codes Testnet mode may use: BinanceTestnet, OKXDemo, BybitDemo, BybitTestnet, DeribitTestnet.</summary>
    public static readonly IReadOnlySet<int> Testnet = new HashSet<int> { BinanceTestnet, OkxDemo, BybitDemo, BybitTestnet, DeribitTestnet };

    public static bool IsTestnet(int marketCode) => Testnet.Contains(marketCode);

    /// <summary>True when an order on <paramref name="marketCode"/> is allowed for <paramref name="mode"/>. Paper never uses a venue.</summary>
    public static bool IsAllowed(ExecutionMode mode, int? marketCode) =>
        mode switch
        {
            ExecutionMode.Paper => true,
            ExecutionMode.Testnet => marketCode is int code && IsTestnet(code),
            ExecutionMode.Live => marketCode is int code && !IsTestnet(code),
            _ => false,
        };
}

/// <summary>
/// Where an account's holdings are read from. Linked wallets always win: an account with an active wallet is valued on
/// the venue whatever its mode, so the funds shown are the funds that exist. The paper ledger is only the no-wallet case.
/// </summary>
public static class HoldingsSource
{
    public static bool HasWallets(IEnumerable<RiaAccountWallet> wallets) => wallets.Any(w => w.IsActive);

    /// <summary>
    /// The gateway mode to read holdings with. Testnet and Live accounts use their own venue gateway (a wallet on the wrong
    /// kind of venue is caught by the MODE_VENUE pre-trade check). A Paper account without wallets uses the paper ledger; one
    /// with wallets uses the venue those wallets are on.
    /// </summary>
    public static ExecutionMode For(RiaAccount account, IReadOnlyList<RiaAccountWallet> wallets)
    {
        if (account.Mode != ExecutionMode.Paper)
        {
            return account.Mode;
        }

        List<int> codes = wallets.Where(w => w.IsActive).Select(w => w.MarketCode).Distinct().ToList();
        if (codes.Count == 0)
        {
            return ExecutionMode.Paper;
        }

        bool anyTestnet = codes.Any(RiaMarketCodes.IsTestnet);
        bool anyLive = codes.Any(c => !RiaMarketCodes.IsTestnet(c));
        if (anyTestnet && anyLive)
        {
            throw new HoldingsSourceException(
                $"Account {account.Id} links testnet and live venues at the same time; unlink one side before it can be valued."
            );
        }

        return anyTestnet ? ExecutionMode.Testnet : ExecutionMode.Live;
    }

    /// <summary>Paper trading simulates fills in the paper ledger, which the venue never sees: refused once wallets are linked.</summary>
    public static string? PaperTradingBlocker(RiaAccount account, IEnumerable<RiaAccountWallet> wallets) =>
        account.Mode == ExecutionMode.Paper && HasWallets(wallets)
            ? "This account has linked wallets, so its funds come from the venue. Switch it to Testnet or Live to trade, or unlink the wallets for paper trading."
            : null;
}

/// <summary>The account's wallets give no single venue to read holdings from. Module-authored message, safe to show.</summary>
public sealed class HoldingsSourceException(string message) : Exception(message);

/// <summary>Codes of <see cref="PreTradeCheckResult.Code"/>.</summary>
public static class CheckCodes
{
    public const string Halt = "HALT";
    public const string FirmActive = "FIRM_ACTIVE";
    public const string WalletLinked = "WALLET_LINKED";
    public const string WalletFree = "WALLET_FREE";
    public const string ModeVenue = "MODE_VENUE";
    public const string MarketData = "MARKET_DATA";
    public const string Restricted = "RESTRICTED";
    public const string DerivativesAllowed = "DERIVATIVES_ALLOWED";
    public const string OptionsAllowed = "OPTIONS_ALLOWED";
    public const string CoveredOptions = "COVERED_OPTIONS";
    public const string MaxOrder = "MAX_ORDER";
    public const string DailyNotional = "DAILY_NOTIONAL";
    public const string Balance = "BALANCE";
    public const string MarginHeadroom = "MARGIN_HEADROOM";
    public const string PostTradeBand = "POST_TRADE_BAND";
    public const string RebalanceDue = "REBALANCE_DUE";
}

/// <summary>Client order ids of module orders: always "RIA-{proposalOrderId}-{n}", unique per child order.</summary>
public static class RiaClientOrderIds
{
    public const string Prefix = "RIA-";

    public static string For(int proposalOrderId, int sequence) =>
        string.Create(CultureInfo.InvariantCulture, $"{Prefix}{proposalOrderId}-{sequence}");

    public static bool IsModuleOrder(string? clientOrderId) =>
        clientOrderId is not null && clientOrderId.StartsWith(Prefix, StringComparison.Ordinal);
}

/// <summary>Asset naming helpers shared by valuation, proposals and execution.</summary>
public static class RiaAssets
{
    private static readonly HashSet<string> UsdStable = new(StringComparer.OrdinalIgnoreCase)
    {
        "USD",
        "USDT",
        "USDC",
        "BUSD",
        "FDUSD",
        "DAI",
        "TUSD",
        "USDP",
        "PYUSD",
    };

    public static bool IsUsdStable(string? asset) => asset is not null && UsdStable.Contains(asset);

    public static string Normalize(string asset) => asset.Trim().ToUpperInvariant();

    /// <summary>USD price of an asset: the snapshot price, or 1 for a USD stablecoin missing from the snapshot.</summary>
    public static decimal? PriceUsd(IReadOnlyDictionary<string, decimal> prices, string asset)
    {
        if (prices.TryGetValue(asset, out decimal price) && price > 0)
        {
            return price;
        }

        string upper = Normalize(asset);
        if (prices.TryGetValue(upper, out price) && price > 0)
        {
            return price;
        }

        return IsUsdStable(asset) ? 1m : null;
    }
}

/// <summary>Parses and formats Deribit-style option instrument names, e.g. "BTC-27DEC26-120000-C" or "BTC_USDC-27DEC26-120000-P".</summary>
public static class OptionInstrumentNames
{
    public sealed record Parsed(string Underlying, string SettlementAsset, DateTime Expiry, decimal Strike, OptionRight Right);

    public static string Format(string underlying, DateTime expiry, decimal strike, OptionRight right) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{RiaAssets.Normalize(underlying)}-{expiry.ToString("dMMMyy", CultureInfo.InvariantCulture).ToUpperInvariant()}-{strike.ToString("0.########", CultureInfo.InvariantCulture)}-{(right == OptionRight.Call ? "C" : "P")}"
        );

    public static Parsed? TryParse(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string[] parts = name.Trim().ToUpperInvariant().Split('-');
        if (parts.Length != 4)
        {
            return null;
        }

        string underlyingPart = parts[0];
        string underlying = underlyingPart;
        string settlement = underlyingPart;
        int underscore = underlyingPart.IndexOf('_');
        if (underscore > 0)
        {
            underlying = underlyingPart[..underscore];
            settlement = underlyingPart[(underscore + 1)..];
        }

        if (
            !DateTime.TryParseExact(
                parts[1],
                ["dMMMyy", "ddMMMyy"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out DateTime expiryDate
            )
        )
        {
            return null;
        }

        if (!decimal.TryParse(parts[2].Replace('D', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal strike))
        {
            return null;
        }

        OptionRight? right = parts[3] switch
        {
            "C" => OptionRight.Call,
            "P" => OptionRight.Put,
            _ => null,
        };
        if (right is null)
        {
            return null;
        }

        // Deribit options expire at 08:00 UTC.
        DateTime expiry = DateTime.SpecifyKind(expiryDate.Date.AddHours(8), DateTimeKind.Utc);
        return new Parsed(underlying, settlement, expiry, strike, right.Value);
    }
}
