// Copied from Katalepsis Horizen.Ria.Tests/Execution/PreTradeChecksTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Integration;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

/// <summary>Every blocking pre-trade check, the mode/venue rules (design §1.7) and the M4.7 live caps.</summary>
public class PreTradeChecksTests
{
    private const int WalletId = 5;

    private static RiaProposalOrder Order(
        InstrumentType instrument = InstrumentType.Spot,
        RiaOrderSide side = RiaOrderSide.Buy,
        decimal notional = 1_000m,
        int? marketCode = RiaMarketCodes.BinanceTestnet,
        int? walletId = WalletId,
        string asset = "BTC",
        bool reduceOnly = false
    ) =>
        new()
        {
            Instrument = instrument,
            Side = side,
            Symbol = instrument == InstrumentType.Spot ? $"{asset}/USDT" : $"{asset}-PERP",
            BaseAsset = asset,
            QuoteAsset = "USDT",
            Quantity = notional / 50_000m,
            ReferencePrice = 50_000m,
            NotionalUsd = notional,
            MarketCode = marketCode,
            WalletId = walletId,
            ReduceOnly = reduceOnly,
        };

    private static PreTradeCheckInput Input(
        ExecutionMode mode = ExecutionMode.Testnet,
        IEnumerable<RiaProposalOrder>? orders = null,
        RiaAccount? account = null,
        bool moduleHalted = false,
        int walletMarket = RiaMarketCodes.BinanceTestnet,
        string? usage = null,
        bool walletDeleted = false,
        decimal cashAfter = 1_000m,
        decimal executedToday = 0m,
        PolicyOutcome? policy = null,
        OrderBuildResult? build = null,
        VenueHoldings? holdings = null,
        RiaPlatformOptions? options = null,
        RiaFirmStatus firmStatus = RiaFirmStatus.Active
    )
    {
        OrderBuildResult result = build ?? new OrderBuildResult { CashAfterUsd = cashAfter };
        if (build is null)
        {
            result.Orders.AddRange(orders ?? [Order(marketCode: walletMarket)]);
        }

        var link = new RiaAccountWallet { WalletId = WalletId, MarketCode = walletMarket, Role = WalletRole.Spot, IsActive = true };
        return new PreTradeCheckInput
        {
            Account = account ?? new RiaAccount { Id = 1, Mode = mode },
            Firm = new RiaFirm { Id = 1, Name = "Test RIA", Status = firmStatus },
            Mode = mode,
            ModuleHalted = moduleHalted,
            Definition = new ModelDefinition(),
            Policy = policy ?? new PolicyOutcome(),
            Build = result,
            Valuation = new AccountValuation
            {
                NavUsd = 10_000m,
                CashAsset = "USDT",
                SpotQuantities = new(StringComparer.OrdinalIgnoreCase) { ["BTC"] = 0.1m, ["USDT"] = 5_000m },
            },
            Market = new MarketSnapshot { Prices = new Dictionary<string, decimal> { ["BTC"] = 50_000m } },
            Holdings = holdings ?? new VenueHoldings(),
            Wallets = new Dictionary<WalletRole, RiaAccountWallet>
            {
                [WalletRole.Spot] = link,
                [WalletRole.Perp] = link,
            },
            WalletInfo = new Dictionary<int, ExistingWalletInfo?>
            {
                [WalletId] = new ExistingWalletInfo(WalletId, "w", walletMarket, "m", "Cex", walletDeleted, null, null),
            },
            WalletUsage = new Dictionary<int, string?> { [WalletId] = usage },
            ExecutedTodayUsd = executedToday,
            Options = options ?? new RiaPlatformOptions(),
        };
    }

    private static PreTradeCheckResult Check(PreTradeCheckInput input, string code) => PreTradeChecks.Run(input).Single(c => c.Code == code);

    private static void ShouldBlock(PreTradeCheckResult check)
    {
        check.Passed.ShouldBeFalse(check.Detail);
        check.Blocking.ShouldBeTrue();
    }

    [Fact]
    public void A_clean_testnet_proposal_passes_every_check()
    {
        List<PreTradeCheckResult> checks = PreTradeChecks.Run(Input());

        checks.Where(c => !c.Passed).ShouldBeEmpty();
        PreTradeChecks.IsApprovable(checks).ShouldBeTrue();
        checks.Select(c => c.Code).ShouldBe(
            [
                CheckCodes.Halt,
                CheckCodes.FirmActive,
                CheckCodes.WalletLinked,
                CheckCodes.WalletFree,
                CheckCodes.ModeVenue,
                CheckCodes.MarketData,
                CheckCodes.Restricted,
                CheckCodes.DerivativesAllowed,
                CheckCodes.OptionsAllowed,
                CheckCodes.CoveredOptions,
                CheckCodes.MaxOrder,
                CheckCodes.DailyNotional,
                CheckCodes.Balance,
                CheckCodes.MarginHeadroom,
                CheckCodes.PostTradeBand,
            ]
        );
    }

    [Fact]
    public void Module_halt_blocks()
    {
        ShouldBlock(Check(Input(moduleHalted: true), CheckCodes.Halt));
    }

    [Fact]
    public void Account_halt_blocks()
    {
        PreTradeCheckResult check = Check(
            Input(account: new RiaAccount { Id = 1, Mode = ExecutionMode.Testnet, IsHalted = true, HaltReason = "client call" }),
            CheckCodes.Halt
        );

        ShouldBlock(check);
        check.Detail.ShouldContain("client call");
    }

    [Fact]
    public void Order_without_a_linked_wallet_blocks_outside_paper()
    {
        ShouldBlock(Check(Input(orders: [Order(walletId: null, marketCode: null)]), CheckCodes.WalletLinked));
        Check(Input(ExecutionMode.Paper, orders: [Order(walletId: null, marketCode: null)]), CheckCodes.WalletLinked).Passed.ShouldBeTrue();
    }

    [Fact]
    public void Deleted_wallet_blocks()
    {
        ShouldBlock(Check(Input(walletDeleted: true), CheckCodes.WalletLinked));
    }

    [Fact]
    public void Wallet_used_by_a_bot_or_fix_balance_operation_blocks()
    {
        PreTradeCheckResult check = Check(Input(usage: "Bot DIAMM #12"), CheckCodes.WalletFree);

        ShouldBlock(check);
        check.Detail.ShouldContain("DIAMM #12");
    }

    [Theory]
    [InlineData(7, true)]
    [InlineData(9, true)]
    [InlineData(11, true)]
    [InlineData(13, true)]
    [InlineData(14, true)]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(8, false)]
    [InlineData(10, false)]
    [InlineData(12, false)]
    [InlineData(15, false)]
    public void Testnet_mode_only_trades_on_testnet_and_demo_venues(int marketCode, bool allowed)
    {
        PreTradeCheckResult check = Check(Input(ExecutionMode.Testnet, walletMarket: marketCode), CheckCodes.ModeVenue);

        check.Passed.ShouldBe(allowed, check.Detail);
        RiaMarketCodes.IsAllowed(ExecutionMode.Testnet, marketCode).ShouldBe(allowed);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3, true)]
    [InlineData(15, true)]
    [InlineData(7, false)]
    [InlineData(9, false)]
    [InlineData(11, false)]
    [InlineData(13, false)]
    [InlineData(14, false)]
    public void Live_mode_never_trades_on_test_venues(int marketCode, bool allowed)
    {
        PreTradeCheckResult check = Check(
            Input(ExecutionMode.Live, walletMarket: marketCode, account: new RiaAccount { Id = 1, Mode = ExecutionMode.Live }),
            CheckCodes.ModeVenue
        );

        check.Passed.ShouldBe(allowed, check.Detail);
        RiaMarketCodes.IsAllowed(ExecutionMode.Live, marketCode).ShouldBe(allowed);
    }

    [Fact]
    public void Live_is_refused_for_demo_accounts_and_accounts_not_switched_to_live()
    {
        ShouldBlock(
            Check(
                Input(ExecutionMode.Live, walletMarket: RiaMarketCodes.Kucoin, account: new RiaAccount { Id = 1, Mode = ExecutionMode.Live, IsDemo = true }),
                CheckCodes.ModeVenue
            )
        );
        ShouldBlock(
            Check(
                Input(ExecutionMode.Live, walletMarket: RiaMarketCodes.Kucoin, account: new RiaAccount { Id = 1, Mode = ExecutionMode.Testnet }),
                CheckCodes.ModeVenue
            )
        );
    }

    [Fact]
    public void Live_options_are_refused_decision_D7()
    {
        ShouldBlock(
            Check(
                Input(
                    ExecutionMode.Live,
                    orders: [Order(InstrumentType.Option, marketCode: RiaMarketCodes.Deribit)],
                    walletMarket: RiaMarketCodes.Deribit,
                    account: new RiaAccount { Id = 1, Mode = ExecutionMode.Live }
                ),
                CheckCodes.ModeVenue
            )
        );
    }

    [Fact]
    public void Paper_mode_never_needs_a_venue()
    {
        Check(Input(ExecutionMode.Paper, orders: [Order(walletId: null, marketCode: null)]), CheckCodes.ModeVenue).Passed.ShouldBeTrue();
        RiaMarketCodes.IsAllowed(ExecutionMode.Paper, null).ShouldBeTrue();
    }

    [Fact]
    public void Buying_a_restricted_asset_blocks_but_selling_it_does_not()
    {
        var policy = new PolicyOutcome { RestrictedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BTC" } };

        ShouldBlock(Check(Input(policy: policy), CheckCodes.Restricted));
        Check(Input(policy: policy, orders: [Order(side: RiaOrderSide.Sell)]), CheckCodes.Restricted).Passed.ShouldBeTrue();
    }

    [Fact]
    public void Perp_orders_without_derivatives_permission_block()
    {
        PreTradeCheckInput input = Input(orders: [Order(InstrumentType.Perp)], policy: new PolicyOutcome { PerpsStripped = true });

        ShouldBlock(Check(input, CheckCodes.DerivativesAllowed));
    }

    [Fact]
    public void A_model_perp_sleeve_the_account_may_not_trade_blocks_even_without_perp_orders()
    {
        ShouldBlock(Check(Input(policy: new PolicyOutcome { PerpsStripped = true }), CheckCodes.DerivativesAllowed));
        ShouldBlock(Check(Input(policy: new PolicyOutcome { OptionsStripped = true }), CheckCodes.OptionsAllowed));
    }

    [Fact]
    public void Unwinding_perps_of_a_model_without_a_perp_sleeve_passes()
    {
        Check(Input(orders: [Order(InstrumentType.Perp, reduceOnly: true)]), CheckCodes.DerivativesAllowed).Passed.ShouldBeTrue();
    }

    [Fact]
    public void Option_orders_without_options_permission_block()
    {
        PreTradeCheckInput input = Input(orders: [Order(InstrumentType.Option)], policy: new PolicyOutcome { OptionsStripped = true });

        ShouldBlock(Check(input, CheckCodes.OptionsAllowed));
    }

    [Fact]
    public void Uncovered_short_options_block()
    {
        var build = new OrderBuildResult { CashAfterUsd = 1_000m };
        build.Orders.Add(Order());
        build.UncoveredShortOptions.Add("sold calls on BTC: 1 vs spot 0.5");

        ShouldBlock(Check(Input(build: build), CheckCodes.CoveredOptions));
    }

    [Fact]
    public void Missing_prices_block()
    {
        var build = new OrderBuildResult { CashAfterUsd = 1_000m };
        build.Orders.Add(Order());
        build.MissingPrices.Add("DOGE");

        ShouldBlock(Check(Input(build: build), CheckCodes.MarketData));
    }

    [Fact]
    public void Order_above_the_account_cap_blocks()
    {
        var account = new RiaAccount { Id = 1, Mode = ExecutionMode.Testnet, MaxOrderUsd = 1_000m };

        ShouldBlock(Check(Input(account: account, orders: [Order(notional: 1_500m)]), CheckCodes.MaxOrder));
        Check(Input(account: account, orders: [Order(notional: 1_000m)]), CheckCodes.MaxOrder).Passed.ShouldBeTrue();
    }

    [Fact]
    public void Live_orders_are_capped_by_the_platform_even_without_an_account_cap()
    {
        var account = new RiaAccount { Id = 1, Mode = ExecutionMode.Live, MaxOrderUsd = 0m };
        var options = new RiaPlatformOptions { MaxLiveOrderUsd = 25_000m };

        ShouldBlock(
            Check(
                Input(ExecutionMode.Live, account: account, walletMarket: RiaMarketCodes.Kucoin, orders: [Order(notional: 30_000m, marketCode: RiaMarketCodes.Kucoin)], options: options),
                CheckCodes.MaxOrder
            )
        );
    }

    [Fact]
    public void Daily_notional_including_today_blocks_above_the_cap()
    {
        var account = new RiaAccount { Id = 1, Mode = ExecutionMode.Testnet, MaxDailyNotionalUsd = 10_000m };

        ShouldBlock(Check(Input(account: account, executedToday: 9_500m, orders: [Order(notional: 1_000m)]), CheckCodes.DailyNotional));
        Check(Input(account: account, executedToday: 9_000m, orders: [Order(notional: 1_000m)]), CheckCodes.DailyNotional).Passed.ShouldBeTrue();
    }

    [Fact]
    public void Live_daily_notional_is_capped_by_the_platform()
    {
        var account = new RiaAccount { Id = 1, Mode = ExecutionMode.Live, MaxDailyNotionalUsd = 1_000_000m };

        ShouldBlock(
            Check(
                Input(
                    ExecutionMode.Live,
                    account: account,
                    walletMarket: RiaMarketCodes.Kucoin,
                    executedToday: 240_000m,
                    orders: [Order(notional: 20_000m, marketCode: RiaMarketCodes.Kucoin)]
                ),
                CheckCodes.DailyNotional
            )
        );
    }

    [Theory]
    [InlineData(ExecutionMode.Paper, 0, 0, null, null)]
    [InlineData(ExecutionMode.Testnet, 1_000, 5_000, 1_000, 5_000)]
    [InlineData(ExecutionMode.Live, 0, 0, 25_000, 250_000)]
    [InlineData(ExecutionMode.Live, 10_000, 100_000, 10_000, 100_000)]
    [InlineData(ExecutionMode.Live, 50_000, 900_000, 25_000, 250_000)]
    public void Caps_are_the_lower_of_the_account_and_in_live_the_platform_cap(
        ExecutionMode mode,
        int accountOrder,
        int accountDaily,
        int? expectedOrder,
        int? expectedDaily
    )
    {
        var account = new RiaAccount { MaxOrderUsd = accountOrder, MaxDailyNotionalUsd = accountDaily };
        var options = new RiaPlatformOptions { MaxLiveOrderUsd = 25_000m, MaxLiveDailyNotionalUsd = 250_000m };

        ExecutionCaps.MaxOrderUsd(account, mode, options).ShouldBe(expectedOrder);
        ExecutionCaps.MaxDailyNotionalUsd(account, mode, options).ShouldBe(expectedDaily);
    }

    [Fact]
    public void Selling_more_than_held_blocks()
    {
        ShouldBlock(Check(Input(orders: [Order(side: RiaOrderSide.Sell, notional: 10_000m)]), CheckCodes.Balance));
    }

    [Fact]
    public void Buying_beyond_the_cash_blocks()
    {
        ShouldBlock(Check(Input(cashAfter: -500m), CheckCodes.Balance));
    }

    [Fact]
    public void Too_little_margin_headroom_blocks()
    {
        var build = new OrderBuildResult { CashAfterUsd = 1_000m };
        build.Orders.Add(Order(InstrumentType.Perp, RiaOrderSide.Sell));
        build.PerpQuantitiesAfter["BTC"] = -2m; // 100k notional, 10k initial margin

        ShouldBlock(Check(Input(build: build, holdings: new VenueHoldings { FreeCollateralUsd = 12_000m }), CheckCodes.MarginHeadroom));
        ShouldBlock(Check(Input(build: build, holdings: new VenueHoldings { FreeCollateralUsd = 1_000_000m, MarginRatio = 0.8m }), CheckCodes.MarginHeadroom));
        Check(Input(build: build, holdings: new VenueHoldings { FreeCollateralUsd = 1_000_000m }), CheckCodes.MarginHeadroom).Passed.ShouldBeTrue();
    }

    [Fact]
    public void Weights_still_outside_the_band_after_trading_block()
    {
        var build = new OrderBuildResult { CashAfterUsd = 1_000m };
        build.Orders.Add(Order());
        build.BandBreaches.Add("ETH");

        ShouldBlock(Check(Input(build: build), CheckCodes.PostTradeBand));
    }

    [Fact]
    public void Executor_recheck_covers_wallets_venue_and_order_size()
    {
        var account = new RiaAccount { Id = 1, Mode = ExecutionMode.Testnet, MaxOrderUsd = 500m };

        List<PreTradeCheckResult> checks = PreTradeChecks.RunVenueRules(Input(account: account, usage: "Bot X", walletMarket: RiaMarketCodes.Binance));

        checks.Select(c => c.Code).ShouldBe([CheckCodes.FirmActive, CheckCodes.WalletLinked, CheckCodes.WalletFree, CheckCodes.ModeVenue, CheckCodes.MaxOrder]);
        checks.Where(c => !c.Passed).Select(c => c.Code).ShouldBe([CheckCodes.WalletFree, CheckCodes.ModeVenue, CheckCodes.MaxOrder]);
    }

    [Theory]
    [InlineData(ExecutionMode.Paper)]
    [InlineData(ExecutionMode.Testnet)]
    [InlineData(ExecutionMode.Live)]
    public void Suspended_firm_blocks_every_mode(ExecutionMode mode)
    {
        ShouldBlock(Check(Input(mode: mode, firmStatus: RiaFirmStatus.Suspended), CheckCodes.FirmActive));
        PreTradeChecks.RunVenueRules(Input(mode: mode, firmStatus: RiaFirmStatus.Suspended)).Single(c => c.Code == CheckCodes.FirmActive).Passed.ShouldBeFalse();
    }

    [Fact]
    public void Onboarding_firm_may_trade_paper_and_testnet_but_not_live()
    {
        Check(Input(mode: ExecutionMode.Paper, firmStatus: RiaFirmStatus.Onboarding), CheckCodes.FirmActive).Passed.ShouldBeTrue();
        Check(Input(mode: ExecutionMode.Testnet, firmStatus: RiaFirmStatus.Onboarding), CheckCodes.FirmActive).Passed.ShouldBeTrue();
        ShouldBlock(Check(Input(mode: ExecutionMode.Live, firmStatus: RiaFirmStatus.Onboarding), CheckCodes.FirmActive));
    }
}
