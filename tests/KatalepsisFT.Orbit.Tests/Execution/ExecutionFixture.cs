// Copied from Katalepsis Horizen.Ria.Tests/Execution/ExecutionFixture.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Execution.Paper;
using KatalepsisFT.Orbit.Integration;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace KatalepsisFT.Orbit.Tests.Execution;

/// <summary>SQLite in-memory RiaDbContext plus the execution services wired with substitutes for the engine, market data and wallets.</summary>
public sealed class ExecutionFixture : IDisposable
{
    private readonly SqliteConnection _connection;

    public ExecutionFixture()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        using RiaDbContext db = NewDb();
        db.Database.EnsureCreated();

        Engine
            .Calculate(Arg.Any<ModelDefinition>(), Arg.Any<MarketSnapshot>(), Arg.Any<AccountState>(), Arg.Any<Func<string, ModelDefinition?>?>())
            .Returns(ci =>
            {
                ModelDefinition d = ci.Arg<ModelDefinition>();
                return new TargetPortfolio
                {
                    SpotWeights = new Dictionary<string, decimal>(d.Weights),
                    PerpWeights = d.Perp is null ? new() : d.Perp.Assets.ToDictionary(a => a, a => -d.Perp.HedgeRatio * d.Weights.GetValueOrDefault(a)),
                    OptionLegs = new List<OptionLegTarget>(Legs),
                    RebalanceDue = RebalanceDue,
                };
            });
        Snapshots.GetAsync(Arg.Any<ModelDefinition>(), Arg.Any<CancellationToken>()).Returns(_ => Market);
        Wallets.GetActiveUsageAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        Wallets
            .GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                int id = ci.Arg<int>();
                return WalletMarkets.TryGetValue(id, out int code)
                    ? new ExistingWalletInfo(id, $"wallet {id}", code, $"market {code}", "Cex", false, null, "abcd**")
                    : null;
            });
    }

    /// <summary>Added for the tax tests: contexts of another type on the same in-memory database.</summary>
    public SqliteConnection Connection => _connection;

    public ITargetEngine Engine { get; } = Substitute.For<ITargetEngine>();
    public IMarketSnapshotProvider Snapshots { get; } = Substitute.For<IMarketSnapshotProvider>();
    public IExistingWalletReader Wallets { get; } = Substitute.For<IExistingWalletReader>();
    public Dictionary<int, int> WalletMarkets { get; } = new();
    public List<OptionLegTarget> Legs { get; } = new();
    public bool RebalanceDue { get; set; } = true;

    public MarketSnapshot Market { get; set; } =
        new()
        {
            AsOf = new DateTime(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc),
            Prices = new Dictionary<string, decimal>
            {
                ["BTC"] = 50_000m,
                ["ETH"] = 2_500m,
                ["SOL"] = 150m,
                ["USDC"] = 1m,
                ["USDT"] = 1m,
            },
        };

    public RiaPlatformOptions Options { get; } = new() { Enabled = true, PaperCostBps = 10m };

    public ExecutionTimings Timings { get; set; } =
        new()
        {
            ChildOrderTimeout = TimeSpan.Zero,
            StatusPollInterval = TimeSpan.Zero,
            RetryDelay = TimeSpan.Zero,
            SpreadSlicesOverTwapWindow = false,
            ValuationStartDelay = TimeSpan.Zero,
            PausePollInterval = TimeSpan.Zero,
        };

    public RiaDbContext NewDb() => new(new DbContextOptionsBuilder<RiaDbContext>().UseSqlite(_connection).Options);

    public ProposalService ProposalService(RiaDbContext db, IVenueGatewayFactory? gateways = null) =>
        new(db, new AccountData(db), Evaluator(db, gateways), Wallets, Microsoft.Extensions.Options.Options.Create(Options), TimeProvider.System, NullLogger<ProposalService>.Instance);

    public ProposalExecutor Executor(RiaDbContext db, IVenueGatewayFactory? gateways = null, IExecutionControl? control = null) =>
        new(
            db,
            gateways ?? PaperFactory(db),
            control ?? Control(db),
            Wallets,
            new AccountData(db),
            Loader(),
            Microsoft.Extensions.Options.Options.Create(Options),
            Timings,
            TimeProvider.System,
            NullLogger<ProposalExecutor>.Instance
        );

    public ExecutionControl Control(RiaDbContext db) => new(db, TimeProvider.System, NullLogger<ExecutionControl>.Instance);

    public ValuationService Valuation(RiaDbContext db, IVenueGatewayFactory? gateways = null) =>
        new(db, new AccountData(db), Evaluator(db, gateways), TimeProvider.System, NullLogger<ValuationService>.Instance);

    public AccountEvaluator Evaluator(RiaDbContext db, IVenueGatewayFactory? gateways) =>
        new(db, new AccountData(db), gateways ?? PaperFactory(db), Loader(), Engine);

    public IVenueGatewayFactory PaperFactory(RiaDbContext db)
    {
        IVenueGatewayFactory factory = Substitute.For<IVenueGatewayFactory>();
        factory.Get(ExecutionMode.Paper).Returns(new PaperVenueGateway(db, Microsoft.Extensions.Options.Options.Create(Options), TimeProvider.System));
        return factory;
    }

    /// <summary>Paper gateway plus the given substitutes for Testnet and Live.</summary>
    public IVenueGatewayFactory Factory(RiaDbContext db, IVenueGateway? testnet = null, IVenueGateway? live = null)
    {
        IVenueGatewayFactory factory = PaperFactory(db);
        if (testnet is not null)
        {
            factory.Get(ExecutionMode.Testnet).Returns(testnet);
        }

        if (live is not null)
        {
            factory.Get(ExecutionMode.Live).Returns(live);
        }

        return factory;
    }

    /// <summary>
    /// A venue gateway substitute that reports the given holdings and quotes bid/ask at the fixture's market price
    /// ± 2 bps (multiplied by <paramref name="priceMove"/> to simulate a market move).
    /// </summary>
    public IVenueGateway VenueGateway(ExecutionMode mode, VenueHoldings holdings, decimal priceMove = 1m)
    {
        IVenueGateway gateway = Substitute.For<IVenueGateway, IVenueQuoteSource>();
        gateway.Mode.Returns(mode);
        gateway
            .GetHoldingsAsync(Arg.Any<RiaAccount>(), Arg.Any<IReadOnlyList<RiaAccountWallet>>(), Arg.Any<CancellationToken>())
            .Returns(holdings);
        ((IVenueQuoteSource)gateway)
            .GetQuoteAsync(Arg.Any<VenueOrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                decimal mid = Market.Prices[ci.Arg<VenueOrderRequest>().BaseAsset] * priceMove;
                return new VenueQuote(mid * 0.9998m, mid * 1.0002m);
            });
        return gateway;
    }

    public MarketSnapshotLoader Loader() => new(Snapshots, NullLogger<MarketSnapshotLoader>.Instance);

    /// <summary>Seeds a firm, an account following a model, and (in Paper) its paper holdings. Returns the account id.</summary>
    public int SeedAccount(
        ModelDefinition definition,
        ExecutionMode mode = ExecutionMode.Paper,
        Dictionary<string, decimal>? spot = null,
        Dictionary<string, decimal>? perps = null,
        RiaPolicy? policy = null,
        RiaAccountRestrictions? restrictions = null,
        string cashAsset = "USDT",
        bool derivativesAllowed = false,
        bool optionsAllowed = false,
        decimal maxOrderUsd = 0m,
        decimal maxDailyUsd = 0m,
        IEnumerable<RiaAccountWallet>? wallets = null,
        bool isDemo = false,
        bool subscribe = true
    )
    {
        using RiaDbContext db = NewDb();
        var firm = new RiaFirm
        {
            Name = "Test RIA",
            Status = RiaFirmStatus.Active,
            PolicyJson = RiaJson.Serialize(policy ?? new RiaPolicy { DerivativesAllowed = true, OptionsAllowed = true, MaxWeightPerAsset = 1m }),
            CreatedAt = DateTime.UtcNow,
        };
        var model = new RiaModel { Code = $"m-{Guid.NewGuid():N}", Name = "Model", CreatedAt = DateTime.UtcNow };
        db.Firms.Add(firm);
        db.Models.Add(model);
        db.SaveChanges();
        var version = new RiaModelVersion
        {
            ModelId = model.Id,
            Version = 1,
            Status = ModelVersionStatus.Approved,
            DefinitionJson = RiaJson.Serialize(definition),
            CreatedAt = DateTime.UtcNow,
        };
        db.ModelVersions.Add(version);
        db.SaveChanges();
        model.CurrentVersionId = version.Id;

        var account = new RiaAccount
        {
            FirmId = firm.Id,
            Name = "SMA",
            Stage = RiaAccountStage.Invested,
            Mode = mode,
            IsDemo = isDemo,
            CashAsset = cashAsset,
            DerivativesAllowed = derivativesAllowed,
            OptionsAllowed = optionsAllowed,
            RestrictionsJson = RiaJson.Serialize(restrictions ?? new RiaAccountRestrictions()),
            MaxOrderUsd = maxOrderUsd,
            MaxDailyNotionalUsd = maxDailyUsd,
            CreatedAt = DateTime.UtcNow,
        };
        foreach (RiaAccountWallet wallet in wallets ?? [])
        {
            account.Wallets.Add(wallet);
            WalletMarkets[wallet.WalletId] = wallet.MarketCode;
        }

        db.Accounts.Add(account);
        db.SaveChanges();
        if (subscribe)
        {
            db.Subscriptions.Add(new RiaSubscription { AccountId = account.Id, ModelId = model.Id, ModelVersionId = version.Id, StartedAt = DateTime.UtcNow });
        }

        foreach ((string asset, decimal quantity) in spot ?? new Dictionary<string, decimal> { [cashAsset] = 10_000m })
        {
            db.PaperHoldings.Add(new RiaPaperHolding { AccountId = account.Id, Instrument = InstrumentType.Spot, Symbol = asset, Quantity = quantity, UpdatedAt = DateTime.UtcNow });
        }

        foreach ((string asset, decimal quantity) in perps ?? new Dictionary<string, decimal>())
        {
            db.PaperHoldings.Add(
                new RiaPaperHolding
                {
                    AccountId = account.Id,
                    Instrument = InstrumentType.Perp,
                    Symbol = asset,
                    Quantity = quantity,
                    AverageCost = 48_000m,
                    UpdatedAt = DateTime.UtcNow,
                }
            );
        }

        db.SaveChanges();
        return account.Id;
    }

    public static RiaAccountWallet Link(int walletId, int marketCode, WalletRole role = WalletRole.Spot) =>
        new()
        {
            WalletId = walletId,
            MarketCode = marketCode,
            WalletName = $"wallet {walletId}",
            Role = role,
            IsActive = true,
            LinkedAt = DateTime.UtcNow,
        };

    public static ModelDefinition Balanced(decimal minTrade = 10m) =>
        new()
        {
            Rule = ModelRules.Static,
            CashAsset = "USDC",
            Weights = new Dictionary<string, decimal> { ["BTC"] = 0.5m, ["ETH"] = 0.3m, ["USDC"] = 0.2m },
            Rebalance = new RebalancePolicy { Band = 0.02m, MinTradeUsd = minTrade, TwapMinutes = 30 },
        };

    public void Approve(int proposalId)
    {
        using RiaDbContext db = NewDb();
        RiaProposal proposal = db.Proposals.Single(p => p.Id == proposalId);
        proposal.Status = ProposalStatus.Approved;
        proposal.ApprovedAt = DateTime.UtcNow;
        db.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();
}
