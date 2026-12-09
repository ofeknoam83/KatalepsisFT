// Copied from Katalepsis Horizen.Ria/Execution/PreTradeChecks.cs at commit 9847e4f.
using System.Globalization;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Integration;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>Order-size and daily-notional caps (M4.7). Null means "no cap".</summary>
public static class ExecutionCaps
{
    /// <summary>Per parent order: the account cap, and in Live never above <see cref="RiaPlatformOptions.MaxLiveOrderUsd"/>.</summary>
    public static decimal? MaxOrderUsd(RiaAccount account, ExecutionMode mode, RiaPlatformOptions options) =>
        Min(account.MaxOrderUsd > 0 ? account.MaxOrderUsd : null, mode == ExecutionMode.Live ? options.MaxLiveOrderUsd : null);

    /// <summary>Per UTC day: the account cap, and in Live never above <see cref="RiaPlatformOptions.MaxLiveDailyNotionalUsd"/>.</summary>
    public static decimal? MaxDailyNotionalUsd(RiaAccount account, ExecutionMode mode, RiaPlatformOptions options) =>
        Min(account.MaxDailyNotionalUsd > 0 ? account.MaxDailyNotionalUsd : null, mode == ExecutionMode.Live ? options.MaxLiveDailyNotionalUsd : null);

    private static decimal? Min(decimal? a, decimal? b) =>
        a is null ? b
        : b is null ? a
        : Math.Min(a.Value, b.Value);
}

public sealed class PreTradeCheckInput
{
    public RiaAccount Account { get; init; } = new();
    public RiaFirm? Firm { get; init; }
    public ExecutionMode Mode { get; init; }
    public bool ModuleHalted { get; init; }
    public ModelDefinition Definition { get; init; } = new();
    public PolicyOutcome Policy { get; init; } = new();
    public OrderBuildResult Build { get; init; } = new();
    public AccountValuation Valuation { get; init; } = new();
    public MarketSnapshot Market { get; init; } = new();
    public VenueHoldings Holdings { get; init; } = new();
    public IReadOnlyDictionary<WalletRole, RiaAccountWallet> Wallets { get; init; } = new Dictionary<WalletRole, RiaAccountWallet>();

    /// <summary>Current state of each linked wallet in the existing Wallets table (null when it no longer exists).</summary>
    public IReadOnlyDictionary<int, ExistingWalletInfo?> WalletInfo { get; init; } = new Dictionary<int, ExistingWalletInfo?>();

    /// <summary>Active use of each wallet in the existing system (null = free).</summary>
    public IReadOnlyDictionary<int, string?> WalletUsage { get; init; } = new Dictionary<int, string?>();
    public decimal ExecutedTodayUsd { get; init; }
    public RiaPlatformOptions Options { get; init; } = new();
}

/// <summary>The pre-trade checks of a proposal (pure). Blocking failures make a proposal not approvable.</summary>
public static class PreTradeChecks
{
    /// <summary>Margin a venue typically requires to open perps (10x), used to estimate margin headroom.</summary>
    public const decimal InitialMarginRate = 0.10m;

    public static bool IsApprovable(IEnumerable<PreTradeCheckResult> checks) => !checks.Any(c => c.Blocking && !c.Passed);

    public static PreTradeCheckResult Halt(RiaAccount account, bool moduleHalted)
    {
        bool halted = moduleHalted || account.IsHalted;
        string detail = moduleHalted ? "The module is halted."
            : account.IsHalted ? $"The account is halted: {account.HaltReason}"
            : "Neither the module nor the account is halted.";
        return new PreTradeCheckResult(CheckCodes.Halt, "No halt in force", !halted, true, detail);
    }

    /// <summary>A suspended firm's accounts never trade; a firm still onboarding may trade in Paper and Testnet only.</summary>
    public static PreTradeCheckResult FirmActive(PreTradeCheckInput input)
    {
        const string title = "Firm active";
        RiaFirmStatus? status = input.Firm?.Status;
        return status switch
        {
            RiaFirmStatus.Suspended => new(CheckCodes.FirmActive, title, false, true, "The firm is suspended."),
            RiaFirmStatus.Onboarding when input.Mode == ExecutionMode.Live => new(
                CheckCodes.FirmActive,
                title,
                false,
                true,
                "The firm is still onboarding; Live trading needs an Active firm."
            ),
            null => new(CheckCodes.FirmActive, title, false, true, "The firm of the account was not found."),
            _ => new(CheckCodes.FirmActive, title, true, true, $"The firm is {status}."),
        };
    }

    public static List<PreTradeCheckResult> Run(PreTradeCheckInput input)
    {
        List<RiaProposalOrder> orders = input.Build.Orders;
        var checks = new List<PreTradeCheckResult>
        {
            Halt(input.Account, input.ModuleHalted),
            FirmActive(input),
            WalletLinked(input, orders),
            WalletFree(input, orders),
            ModeVenue(input, orders),
            MarketData(input),
            Restricted(input, orders),
            Allowed(
                CheckCodes.DerivativesAllowed,
                "Derivatives allowed",
                orders.Any(o => o.Instrument == InstrumentType.Perp),
                input.Policy.PerpsStripped,
                "perp"
            ),
            Allowed(
                CheckCodes.OptionsAllowed,
                "Options allowed",
                orders.Any(o => o.Instrument == InstrumentType.Option),
                input.Policy.OptionsStripped,
                "option"
            ),
            Covered(input),
            MaxOrder(input, orders),
            DailyNotional(input, orders),
            Balance(input),
            MarginHeadroom(input),
            PostTradeBand(input),
        };
        return checks;
    }

    /// <summary>
    /// Rules the executor re-checks right before it starts (or resumes): wallets, mode/venue and the order-size cap,
    /// so a cap lowered or a wallet taken by a bot after approval still stops execution.
    /// </summary>
    public static List<PreTradeCheckResult> RunVenueRules(PreTradeCheckInput input)
    {
        List<RiaProposalOrder> orders = input.Build.Orders;
        return [FirmActive(input), WalletLinked(input, orders), WalletFree(input, orders), ModeVenue(input, orders), MaxOrder(input, orders)];
    }

    private static PreTradeCheckResult WalletLinked(PreTradeCheckInput input, List<RiaProposalOrder> orders)
    {
        const string title = "Venue wallet linked";
        if (input.Mode == ExecutionMode.Paper)
        {
            return new(CheckCodes.WalletLinked, title, true, true, "Paper mode does not need a wallet.");
        }

        var missing = orders
            .Where(o => o.WalletId is null || o.MarketCode is null)
            .Select(o => o.Instrument)
            .Distinct()
            .Select(i => RoleFor(i).ToString())
            .ToList();
        var inactive = orders
            .Where(o => o.WalletId is int id && !input.Wallets.Values.Any(w => w.WalletId == id && w.IsActive))
            .Select(o => o.WalletId!.Value)
            .Distinct()
            .ToList();
        var gone = orders
            .Where(o => o.WalletId is int id && (!input.WalletInfo.TryGetValue(id, out ExistingWalletInfo? info) || info is null || info.IsDeleted))
            .Select(o => o.WalletId!.Value)
            .Distinct()
            .ToList();
        var changed = orders
            .Where(o =>
                o.WalletId is int id && input.WalletInfo.TryGetValue(id, out ExistingWalletInfo? info) && info is not null && info.MarketCode != o.MarketCode
            )
            .Select(o => o.WalletId!.Value)
            .Distinct()
            .ToList();

        var problems = new List<string>();
        if (missing.Count > 0)
        {
            problems.Add($"no active {string.Join("/", missing)} wallet linked");
        }

        if (inactive.Count > 0)
        {
            problems.Add($"wallet link no longer active: {string.Join(", ", inactive)}");
        }

        if (gone.Count > 0)
        {
            problems.Add($"wallet deleted or not found: {string.Join(", ", gone)}");
        }

        if (changed.Count > 0)
        {
            problems.Add($"wallet venue changed since it was linked: {string.Join(", ", changed)}");
        }

        return problems.Count == 0
            ? new(CheckCodes.WalletLinked, title, true, true, "Every order has an active linked wallet.")
            : new(CheckCodes.WalletLinked, title, false, true, Capitalize(string.Join("; ", problems)) + ".");
    }

    private static PreTradeCheckResult WalletFree(PreTradeCheckInput input, List<RiaProposalOrder> orders)
    {
        const string title = "Wallet not used elsewhere";
        if (input.Mode == ExecutionMode.Paper)
        {
            return new(CheckCodes.WalletFree, title, true, true, "Paper mode does not use a wallet.");
        }

        var used = orders
            .Where(o => o.WalletId is not null)
            .Select(o => o.WalletId!.Value)
            .Distinct()
            .Select(id => (Id: id, Usage: input.WalletUsage.TryGetValue(id, out string? u) ? u : "usage unknown"))
            .Where(x => x.Usage is not null)
            .ToList();
        return used.Count == 0
            ? new(CheckCodes.WalletFree, title, true, true, "No bot or fix-balance operation uses the wallets.")
            : new(CheckCodes.WalletFree, title, false, true, string.Join("; ", used.Select(x => $"wallet {x.Id} is in use: {x.Usage}")) + ".");
    }

    private static PreTradeCheckResult ModeVenue(PreTradeCheckInput input, List<RiaProposalOrder> orders)
    {
        const string title = "Mode and venue rules";
        var problems = new List<string>();
        switch (input.Mode)
        {
            case ExecutionMode.Paper:
                return new(CheckCodes.ModeVenue, title, true, true, "Paper mode never calls a venue.");
            case ExecutionMode.Testnet:
                foreach (RiaProposalOrder o in orders.Where(o => o.MarketCode is not int code || !RiaMarketCodes.IsTestnet(code)))
                {
                    problems.Add($"{o.Symbol} would trade on market {o.MarketCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}, not a testnet/demo venue");
                }

                break;
            case ExecutionMode.Live:
                if (input.Account.Mode != ExecutionMode.Live)
                {
                    problems.Add("the account is not switched to Live");
                }

                if (input.Account.IsDemo || input.Firm?.IsDemo == true)
                {
                    problems.Add("demo accounts can never trade Live");
                }

                foreach (RiaProposalOrder o in orders.Where(o => o.MarketCode is not int code || RiaMarketCodes.IsTestnet(code)))
                {
                    problems.Add($"{o.Symbol} would trade on market {o.MarketCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}, a test venue");
                }

                if (orders.Any(o => o.Instrument == InstrumentType.Option))
                {
                    problems.Add("options run in Paper and on Deribit Testnet only (decision D7)");
                }

                break;
        }

        foreach (RiaProposalOrder o in orders.Where(o => o.WalletId is int))
        {
            if (input.WalletInfo.TryGetValue(o.WalletId!.Value, out ExistingWalletInfo? info) && info?.MarketCode is int current && !RiaMarketCodes.IsAllowed(input.Mode, current))
            {
                problems.Add($"wallet {info.Id} is on market {current}, not allowed in {input.Mode}");
            }
        }

        problems = problems.Distinct().ToList();
        return problems.Count == 0
            ? new(CheckCodes.ModeVenue, title, true, true, $"Every venue is allowed in {input.Mode} mode.")
            : new(CheckCodes.ModeVenue, title, false, true, Capitalize(string.Join("; ", problems)) + ".");
    }

    private static PreTradeCheckResult MarketData(PreTradeCheckInput input)
    {
        List<string> missing = input.Build.MissingPrices.Distinct().ToList();
        return missing.Count == 0
            ? new(CheckCodes.MarketData, "Prices available", true, true, "Every held and targeted instrument has a price.")
            : new(CheckCodes.MarketData, "Prices available", false, true, $"No price for: {string.Join(", ", missing)}.");
    }

    private static PreTradeCheckResult Restricted(PreTradeCheckInput input, List<RiaProposalOrder> orders)
    {
        const string title = "Restricted assets";
        var violations = orders
            .Where(o => input.Policy.RestrictedSet.Contains(o.BaseAsset) && IncreasesExposure(o))
            .Select(o => o.Symbol)
            .ToList();
        if (violations.Count > 0)
        {
            return new(CheckCodes.Restricted, title, false, true, $"Orders would add restricted assets: {string.Join(", ", violations)}.");
        }

        var notes = new List<string>();
        if (input.Policy.RestrictedAssets.Count > 0)
        {
            notes.Add($"target of {string.Join(", ", input.Policy.RestrictedAssets)} moved to cash");
        }

        if (input.Policy.CappedAssets.Count > 0)
        {
            notes.Add($"capped by max weight: {string.Join(", ", input.Policy.CappedAssets)}");
        }

        return new(CheckCodes.Restricted, title, true, true, notes.Count == 0 ? "No restricted asset is bought." : Capitalize(string.Join("; ", notes)) + ".");
    }

    /// <summary>
    /// Blocking when the model has a sleeve the account or firm does not allow: without it the account would run a
    /// different strategy (e.g. a basis model as unhedged spot). Orders that only unwind positions of a model without
    /// such a sleeve pass.
    /// </summary>
    private static PreTradeCheckResult Allowed(string code, string title, bool hasOrders, bool stripped, string kind)
    {
        if (stripped)
        {
            return new(
                code,
                title,
                false,
                true,
                $"The model has a {kind} sleeve, but the account or its firm does not allow {kind}s. Allow them or follow a model without {kind}s."
            );
        }

        return hasOrders
            ? new(code, title, true, true, $"The account may trade {kind}s.")
            : new(code, title, true, true, $"No {kind} orders.");
    }

    private static PreTradeCheckResult Covered(PreTradeCheckInput input)
    {
        const string title = "Short options covered";
        return input.Build.UncoveredShortOptions.Count == 0
            ? new(CheckCodes.CoveredOptions, title, true, true, "Every sold call is covered by spot and every sold put by cash.")
            : new(CheckCodes.CoveredOptions, title, false, true, Capitalize(string.Join("; ", input.Build.UncoveredShortOptions)) + ". Naked short options are never allowed.");
    }

    private static PreTradeCheckResult MaxOrder(PreTradeCheckInput input, List<RiaProposalOrder> orders)
    {
        const string title = "Maximum order size";
        decimal? cap = ExecutionCaps.MaxOrderUsd(input.Account, input.Mode, input.Options);
        if (cap is null)
        {
            return new(CheckCodes.MaxOrder, title, true, true, "No order-size cap is set for this account.");
        }

        var over = orders.Where(o => o.NotionalUsd > cap.Value).ToList();
        return over.Count == 0
            ? new(CheckCodes.MaxOrder, title, true, true, $"Every order is at most {cap.Value:0.##} USD.")
            : new(
                CheckCodes.MaxOrder,
                title,
                false,
                true,
                $"Orders above the {cap.Value:0.##} USD cap: {string.Join(", ", over.Select(o => $"{o.Symbol} {o.NotionalUsd:0.##} USD"))}."
            );
    }

    private static PreTradeCheckResult DailyNotional(PreTradeCheckInput input, List<RiaProposalOrder> orders)
    {
        const string title = "Daily notional";
        decimal? cap = ExecutionCaps.MaxDailyNotionalUsd(input.Account, input.Mode, input.Options);
        decimal total = input.ExecutedTodayUsd + orders.Sum(o => o.NotionalUsd);
        if (cap is null)
        {
            return new(CheckCodes.DailyNotional, title, true, true, $"No daily cap is set; {total:0.##} USD today including this proposal.");
        }

        return total <= cap.Value
            ? new(CheckCodes.DailyNotional, title, true, true, $"{total:0.##} USD today including this proposal, cap {cap.Value:0.##} USD.")
            : new(
                CheckCodes.DailyNotional,
                title,
                false,
                true,
                $"{input.ExecutedTodayUsd:0.##} USD already executed today plus {orders.Sum(o => o.NotionalUsd):0.##} USD would exceed the {cap.Value:0.##} USD cap."
            );
    }

    private static PreTradeCheckResult Balance(PreTradeCheckInput input)
    {
        const string title = "Enough balance";
        decimal tolerance = Math.Max(1m, input.Valuation.NavUsd * 0.0005m);
        var oversold = input
            .Build.Orders.Where(o => o.Instrument == InstrumentType.Spot && o.Side == RiaOrderSide.Sell)
            .Where(o => o.Quantity > input.Valuation.SpotQuantities.GetValueOrDefault(o.BaseAsset) + 0.0000000001m)
            .Select(o => o.Symbol)
            .ToList();
        if (oversold.Count > 0)
        {
            return new(CheckCodes.Balance, title, false, true, $"Sells larger than holdings: {string.Join(", ", oversold)}.");
        }

        return input.Build.CashAfterUsd >= -tolerance
            ? new(CheckCodes.Balance, title, true, true, $"Cash after the orders: {input.Build.CashAfterUsd:0.##} USD.")
            : new(CheckCodes.Balance, title, false, true, $"Buys exceed the available cash by {-input.Build.CashAfterUsd:0.##} USD.");
    }

    private static PreTradeCheckResult MarginHeadroom(PreTradeCheckInput input)
    {
        const string title = "Margin headroom";
        decimal minHeadroom = input.Definition.Perp?.MinMarginHeadroom ?? 0.30m;
        decimal gross = input
            .Build.PerpQuantitiesAfter.Where(x => x.Value != 0)
            .Sum(x => Math.Abs(x.Value) * (RiaAssets.PriceUsd(input.Market.Prices, x.Key) ?? input.Valuation.Prices.GetValueOrDefault(x.Key)));
        bool tradesPerps = input.Build.Orders.Any(o => o.Instrument == InstrumentType.Perp);
        if (gross == 0 && !tradesPerps)
        {
            return new(CheckCodes.MarginHeadroom, title, true, true, "No perp positions.");
        }

        decimal collateral = input.Holdings.FreeCollateralUsd ?? input.Valuation.NavUsd;
        decimal estimated = collateral > 0 ? 1m - gross * InitialMarginRate / collateral : 0m;
        decimal headroom = input.Holdings.MarginRatio is decimal ratio ? Math.Min(estimated, 1m - ratio) : estimated;
        string detail =
            $"Headroom {headroom:P1} after the orders (minimum {minHeadroom:P0}); gross perp notional {gross:0.##} USD"
            + (input.Holdings.MarginRatio is null ? ", estimated at 10x initial margin." : $", venue margin ratio {input.Holdings.MarginRatio:P1}.");
        return new(CheckCodes.MarginHeadroom, title, headroom >= minHeadroom, true, detail);
    }

    private static PreTradeCheckResult PostTradeBand(PreTradeCheckInput input)
    {
        const string title = "Within band after trading";
        decimal band = input.Definition.Rebalance.Band;
        return input.Build.BandBreaches.Count == 0
            ? new(CheckCodes.PostTradeBand, title, true, true, $"Every weight is within ±{band * 100:0.##} pp of target after the orders.")
            : new(CheckCodes.PostTradeBand, title, false, true, $"Still outside ±{band * 100:0.##} pp after the orders: {string.Join(", ", input.Build.BandBreaches)}.");
    }

    private static bool IncreasesExposure(RiaProposalOrder order) =>
        order.Instrument switch
        {
            InstrumentType.Spot => order.Side == RiaOrderSide.Buy,
            _ => !order.ReduceOnly,
        };

    public static WalletRole RoleFor(InstrumentType instrument) =>
        instrument switch
        {
            InstrumentType.Perp => WalletRole.Perp,
            InstrumentType.Option => WalletRole.Options,
            _ => WalletRole.Spot,
        };

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
