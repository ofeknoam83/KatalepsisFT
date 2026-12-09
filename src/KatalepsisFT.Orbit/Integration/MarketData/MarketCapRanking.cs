// AssetCategories is copied from Katalepsis Horizen.Ria/Integration/MarketData/CoinMarketCapMarketCaps.cs at commit 9847e4f.
// The ranking itself is written here: Katalepsis reads it from its CoinMarketCap client, which this system does not have.
using System.Globalization;
using System.Text.Json;
using KatalepsisFT.Orbit.Engine;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Integration.MarketData;

/// <summary>Index categories from tags where a source gives them, with a fixed list for the well-known cases.</summary>
public static class AssetCategories
{
    public const string Stablecoin = "stablecoin";
    public const string Wrapped = "wrapped";
    public const string Meme = "meme";

    private static readonly HashSet<string> KnownStablecoins = new(StringComparer.OrdinalIgnoreCase)
    {
        "USDT", "USDC", "DAI", "FDUSD", "TUSD", "USDE", "PYUSD", "USDS", "USD1", "USDP", "BUSD", "FRAX", "USDD", "GUSD", "LUSD",
        "USDY", "USDX", "USDB", "EURC", "EURT", "RLUSD", "USD0", "BFUSD", "SUSDE", "XAUT", "PAXG",
        // Added here: dollar and euro tokens, tokenised funds and gold in the supply table below that Katalepsis'
        // list does not know. Without tags from a data source, the list is the only thing that keeps them out of an index.
        "USDG", "U", "OUSD", "USDF", "USDGO", "GHO", "YLDS", "REUSD", "EURSAFO", "SAFO", "USYC", "BUIDL", "USTB", "SOFID",
        "JAAA", "EUTBL", "OUSG", "KAU",
    };

    private static readonly HashSet<string> KnownWrapped = new(StringComparer.OrdinalIgnoreCase)
    {
        "WBTC", "WETH", "STETH", "WSTETH", "WEETH", "CBBTC", "RETH", "CBETH", "METH", "WBETH", "BTCB", "WBNB", "TBTC", "SOLVBTC",
        "LBTC", "JITOSOL", "MSOL", "BNSOL", "EZETH", "RSETH", "WTRX", "WAVAX", "WMATIC", "WSOL", "CLBTC", "BBTC",
    };

    private static readonly HashSet<string> KnownMemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DOGE", "SHIB", "PEPE", "BONK", "WIF", "FLOKI", "TRUMP", "BRETT", "POPCAT", "MOG", "FARTCOIN", "SPX", "PENGU", "MEW",
        "BOME", "TURBO", "NEIRO", "PNUT", "BABYDOGE", "MEME", "DOGS", "BABY", "APEPE",
    };

    public static IReadOnlyList<string> FromTags(string symbol, IEnumerable<string> tags)
    {
        var categories = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string raw in tags)
        {
            string tag = raw.ToLowerInvariant();
            if (tag.Contains("stablecoin", StringComparison.Ordinal))
            {
                categories.Add(Stablecoin);
            }

            if (tag.Contains("wrapped", StringComparison.Ordinal) || tag.Contains("bridged", StringComparison.Ordinal)
                || tag.Contains("liquid-staking-derivatives", StringComparison.Ordinal) || tag.Contains("liquid-restaking", StringComparison.Ordinal))
            {
                categories.Add(Wrapped);
            }

            if (tag.Contains("meme", StringComparison.Ordinal))
            {
                categories.Add(Meme);
            }
        }

        if (KnownStablecoins.Contains(symbol))
        {
            categories.Add(Stablecoin);
        }

        if (KnownWrapped.Contains(symbol))
        {
            categories.Add(Wrapped);
        }

        if (KnownMemes.Contains(symbol))
        {
            categories.Add(Meme);
        }

        return categories.ToList();
    }
}

/// <summary>
/// Market-cap ranking for index models, from sources that need no key: the circulating supply of each asset as it
/// stood on <see cref="SupplyAsOf"/>, multiplied by Binance's current price, for the assets Binance trades. Supply moves slowly, so the ranking
/// follows the market through price. A failed price read falls back to the last ranking read, then to the stored
/// prices of the same day as the supplies; it never fails an index model outright.
/// Historical rankings are not offered; a backtest then applies today's ranking to its whole period and says so.
/// </summary>
public sealed class MarketCapRanking(IHttpClientFactory httpFactory, IMemoryCache cache, ILogger<MarketCapRanking> logger)
{
    /// <summary>The day the supply table was read (CoinGecko's public market list).</summary>
    public static readonly DateOnly SupplyAsOf = new(2026, 12, 9);

    public const string Source = "circulating supply on 9 Dec 2026 × Binance price";

    private static IReadOnlyList<AssetMarketCap>? _lastGood;

    public Task<IReadOnlyList<AssetMarketCap>> GetLatestAsync(int count, CancellationToken cancellationToken) =>
        PublicApi.CachedAsync<IReadOnlyList<AssetMarketCap>>(
            cache,
            $"orbit:caps:latest:{count}",
            PublicApi.LiveTtl,
            async () =>
            {
                Dictionary<string, (decimal Price, decimal VolumeUsd)> live;
                try
                {
                    live = await LivePricesAsync(cancellationToken);
                }
                catch (Exception e) when (e is MarketDataUnavailableException or JsonException or FormatException)
                {
                    if (_lastGood is not null)
                    {
                        logger.LogWarning("Orbit market data: prices for the ranking could not be read ({Reason}); the last ranking is used", e.Message);
                        return _lastGood.Take(count).ToList();
                    }

                    logger.LogWarning("Orbit market data: prices for the ranking could not be read ({Reason}); stored prices of {Day} are used", e.Message, SupplyAsOf);
                    live = [];
                }

                List<AssetMarketCap> ranking = Rank(live);
                if (live.Count > 0)
                {
                    _lastGood = ranking;
                }

                return ranking.Take(count).ToList();
            }
        );

    /// <summary>Not available from a free source. The caller applies today's ranking to the whole period and notes it.</summary>
    public Task<(IReadOnlyList<(DateTime AsOf, IReadOnlyList<AssetMarketCap> Ranking)>? Rankings, string? Problem)> GetHistoricalAsync(
        IReadOnlyList<string> symbols,
        IReadOnlyDictionary<string, IReadOnlyList<string>> categories,
        IReadOnlyList<DateTime> dates,
        CancellationToken cancellationToken
    ) =>
        Task.FromResult<(IReadOnlyList<(DateTime, IReadOnlyList<AssetMarketCap>)>?, string?)>((null, "no history of market caps is connected"));

    /// <summary>
    /// With live prices, only assets Binance trades against USDT are ranked (stablecoins aside, which are worth 1):
    /// an index can hold nothing else, and the engine would otherwise ask Binance about each missing one in turn.
    /// </summary>
    internal static List<AssetMarketCap> Rank(IReadOnlyDictionary<string, (decimal Price, decimal VolumeUsd)> live) =>
        Supplies
            .Where(s => live.Count == 0 || live.ContainsKey(s.Symbol) || AssetCategories.FromTags(s.Symbol, []).Contains(AssetCategories.Stablecoin))
            .Select(s =>
            {
                bool found = live.TryGetValue(s.Symbol, out (decimal Price, decimal VolumeUsd) now) && now.Price > 0m;
                decimal price = found ? now.Price : s.Price;
                // The index rules ask for a traded volume across the market. Binance's own USDT pair is about a tenth
                // of that for most assets, so alone it would fail assets the rule means to keep. The stored figure is
                // the market's for the day of the table; today's Binance volume replaces it only when it is larger.
                decimal volume = found ? Math.Max(now.VolumeUsd, s.VolumeUsd) : s.VolumeUsd;
                return (s.Symbol, Cap: s.Supply * price, Volume: volume);
            })
            .OrderByDescending(c => c.Cap)
            .Select((c, i) => new AssetMarketCap(c.Symbol, c.Cap, i + 1, c.Volume, AssetCategories.FromTags(c.Symbol, [])))
            .ToList();

    /// <summary>Last price and 24-hour traded value of every USDT pair on Binance spot, in one request.</summary>
    private async Task<Dictionary<string, (decimal Price, decimal VolumeUsd)>> LivePricesAsync(CancellationToken cancellationToken)
    {
        string url = $"{BinancePublicClient.SpotBaseUrl}/api/v3/ticker/24hr";
        ApiResponse response = await PublicApi.GetAsync(httpFactory, MarketDataHttpClients.Binance, url, cancellationToken);
        if (!response.IsSuccess)
        {
            throw new MarketDataUnavailableException($"Binance answered {(int)response.Status} for its price list.");
        }

        var result = new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase);
        using JsonDocument document = JsonDocument.Parse(response.Body);
        foreach (JsonElement row in document.RootElement.EnumerateArray())
        {
            string? pair = row.GetProperty("symbol").GetString();
            if (pair is null || !pair.EndsWith("USDT", StringComparison.Ordinal))
            {
                continue;
            }

            decimal price = PublicApi.ParseNullableDecimal(row, "lastPrice") ?? 0m;
            decimal volume = PublicApi.ParseNullableDecimal(row, "quoteVolume") ?? 0m;
            if (price > 0m)
            {
                result[pair[..^4]] = (price, volume);
            }
        }

        return result;
    }

    /// <summary>
    /// Symbol, circulating supply, and the price and market-wide 24-hour volume of the same day. The price is used only
    /// when no live price is read; the volume is the floor of the liquidity figure (see <see cref="Rank"/>).
    /// An asset that is not here cannot enter an index: the table holds the 148 largest of its day.
    /// </summary>
    private static readonly (string Symbol, decimal Supply, decimal Price, decimal VolumeUsd)[] Supplies =
    [
        ("BTC", 20123006m, 49674m, 37964024698m),
        ("ETH", 122288006m, 1484.36m, 13218032160m),
        ("USDT", 171893315992m, 0.999901m, 52234450469m),
        ("USDC", 69659647372m, 0.99997m, 14909462461m),
        ("BNB", 131508860m, 452.43m, 764439584m),
        ("XRP", 63746614746m, 0.799773m, 1704165194m),
        ("SOL", 593865983m, 61.19m, 3433940618m),
        ("TRX", 95078984966m, 0.270874m, 319825510m),
        ("HYPE", 237565627m, 62.21m, 990934799m),
        ("ZEC", 17086094m, 738.02m, 626111745m),
        ("LEO", 919857852m, 9.06m, 421123m),
        ("DOGE", 157084812859m, 0.04842772m, 447755225m),
        ("USDS", 7275710997m, 1.0m, 392251037m),
        ("XMR", 18841736m, 348.55m, 48168835m),
        ("WBT", 118561586m, 51.03m, 204366497m),
        ("LINK", 766849970m, 7.33m, 222260927m),
        ("ADA", 37597273409m, 0.129048m, 229383128m),
        ("USDE", 4581011430m, 0.999903m, 35178915m),
        ("XLM", 35546884213m, 0.121714m, 87171972m),
        ("DAI", 4201493349m, 1.0m, 138984332m),
        ("BCH", 20128184m, 184.87m, 101828445m),
        ("NEAR", 1313928974m, 2.74m, 722768332m),
        ("XAUT", 808995m, 3748.08m, 179242499m),
        ("RLUSD", 2906435088m, 1.0m, 469824746m),
        ("CC", 40189724517m, 0.069248m, 10233394m),
        ("LTC", 77916862m, 35.43m, 198643157m),
        ("AVAX", 446956357m, 5.72m, 152050723m),
        ("USDG", 2499588326m, 1.0m, 356118055m),
        ("PYUSD", 2469344913m, 1.0m, 114273664m),
        ("SUI", 4159640599m, 0.587828m, 231461214m),
        ("USDY", 2041108832m, 1.16m, 6013908m),
        ("UNI", 606227896m, 3.86m, 273014569m),
        ("GRAM", 2906869893m, 0.771023m, 33618293m),
        ("EURSAFO", 2021301433m, 1.11m, 0m),
        ("USYC", 1936099362m, 1.15m, 0m),
        ("HBAR", 44327631147m, 0.04777884m, 68060767m),
        ("USD1", 2112853792m, 0.999112m, 471635411m),
        ("BUIDL", 1961153661m, 1.0m, 0m),
        ("SHIB", 589237791452410m, 3.3e-06m, 45209617m),
        ("CRO", 51986278971m, 0.03534721m, 5275346m),
        ("TAO", 11733079m, 148.15m, 107429308m),
        ("OKB", 21000000m, 81.2m, 25116553m),
        ("QNT", 14556178m, 116.89m, 35281019m),
        ("PAXG", 441375m, 3742.93m, 140201767m),
        ("U", 1626766879m, 1.0m, 232177168m),
        ("PEPE", 420690000000000m, 3.6e-06m, 298131535m),
        ("BTW", 718250828m, 2.1m, 28565952m),
        ("OUSD", 1503009973m, 1.0m, 5102363m),
        ("USDF", 1470319032m, 0.996172m, 987846m),
        ("AAVE", 15446023m, 90.34m, 165499556m),
        ("USDD", 1386375464m, 0.99868m, 1559202m),
        ("ENA", 13593750000m, 0.098367m, 598043009m),
        ("BFUSD", 1320000000m, 0.999223m, 8665131m),
        ("M", 2307028075m, 0.549434m, 2382964m),
        ("PIEVERSE", 274750000m, 4.31m, 24252300m),
        ("VVV", 49415254m, 23.68m, 36378452m),
        ("RAIN", 714415499426m, 0.00163335m, 8320485m),
        ("HTX", 888846370538192m, 1.3e-06m, 85658558m),
        ("JST", 8018019872m, 0.14443m, 19767714m),
        ("ONDO", 4869330647m, 0.226m, 103709953m),
        ("SKY", 23259898476m, 0.04444459m, 10087784m),
        ("ASTER", 2530177867m, 0.394428m, 58514712m),
        ("USDGO", 970881947m, 1.0m, 28804293m),
        ("BGB", 699992030m, 1.31m, 7168409m),
        ("DOT", 1715926001m, 0.528979m, 89457646m),
        ("MORPHO", 706716552m, 1.23m, 14837697m),
        ("ICP", 559259026m, 1.55m, 28232906m),
        ("PUMP", 350113256172m, 0.00242454m, 69087201m),
        ("ALGO", 9086067082m, 0.092173m, 111706656m),
        ("MNT", 3312003383m, 0.25043m, 17331118m),
        ("USTB", 71263614m, 11.31m, 0m),
        ("WLD", 3824915881m, 0.204932m, 86583525m),
        ("GHO", 764000000m, 0.999666m, 3619347m),
        ("ETC", 159274472m, 4.63m, 20019089m),
        ("NIGHT", 16607399401m, 0.04420121m, 9240891m),
        ("GT", 116989870m, 6.27m, 12787375m),
        ("KAS", 27851075311m, 0.02585659m, 10739372m),
        ("SOFID", 712565204m, 0.99975m, 166998282m),
        ("ARB", 6997670388m, 0.099155m, 76454487m),
        ("JUP", 3319369204m, 0.201828m, 38091274m),
        ("POL", 10664210785m, 0.061411m, 39275201m),
        ("KCS", 139655021m, 4.63m, 4224683m),
        ("JAAA", 578822274m, 1.06m, 0m),
        ("RENDER", 556835596m, 1.096m, 30044272m),
        ("PEARL", 403545414m, 1.4m, 9467328m),
        ("PI", 11412415196m, 0.04890444m, 2710061m),
        ("NEXO", 1000000000m, 0.55469m, 3760781m),
        ("ATOM", 546545484m, 1.005m, 24338815m),
        ("USD0", 535515263m, 0.998807m, 866273m),
        ("BDX", 7872375782m, 0.067693m, 7926935m),
        ("EURC", 471937870m, 1.085m, 32192684m),
        ("INJ", 100000000m, 5.09m, 74394089m),
        ("TUSD", 494515083m, 0.999838m, 15393224m),
        ("EUTBL", 424743065m, 1.16m, 0m),
        ("XDC", 19946688440m, 0.02367977m, 10630825m),
        ("LIT", 250000000m, 1.84m, 42607111m),
        ("ZRO", 655416178m, 0.658667m, 60143678m),
        ("CAKE", 316812018m, 1.34m, 29623635m),
        ("STX", 1889020140m, 0.210068m, 10845494m),
        ("DASH", 12869744m, 28.79m, 32572377m),
        ("FLR", 88045312149m, 0.00401497m, 1837592m),
        ("VET", 85985041177m, 0.00404973m, 4186544m),
        ("ETHFI", 998535999m, 0.346793m, 19474170m),
        ("FIL", 855772676m, 0.394028m, 49288842m),
        ("HASH", 61145379535m, 0.00550775m, 6787m),
        ("STRK", 7905846754m, 0.042298m, 224823394m),
        ("DRV", 1063275553m, 0.30829m, 10578994m),
        ("BTT", 968370461642604m, 3.36653e-07m, 24937767m),
        ("KAU", 2701486m, 120.26m, 115542m),
        ("RAY", 269963496m, 1.18m, 14185313m),
        ("PYTH", 7874957731m, 0.04053421m, 11812952m),
        ("APT", 890184096m, 0.349033m, 20807179m),
        ("APEPE", 210000000000000m, 1.48e-06m, 8827646m),
        ("OUSG", 2611193m, 117.55m, 0m),
        ("BSV", 20121906m, 14.82m, 15140864m),
        ("REUSD", 265011580m, 1.12m, 13689744m),
        ("STABLE", 17998900010m, 0.01621609m, 9017004m),
        ("SAFO", 267601159m, 1.031m, 0m),
        ("YLDS", 275557557m, 1.0m, 53055563m),
        ("AERO", 797247348m, 0.325098m, 59955888m),
    ];
}

/// <summary>Formatting helpers for notes.</summary>
internal static class Notes
{
    public static string Day(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
