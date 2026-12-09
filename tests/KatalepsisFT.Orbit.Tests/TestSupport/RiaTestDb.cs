// Copied from Katalepsis Horizen.Ria.Tests/TestSupport/RiaTestDb.cs at commit 9847e4f.
using System.Security.Claims;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace KatalepsisFT.Orbit.Tests.TestSupport;

/// <summary>An open SQLite in-memory database with the RIA schema. Each <see cref="NewContext"/> shares it.</summary>
public sealed class RiaTestDb : IDisposable
{
    private readonly SqliteConnection _connection;

    public RiaTestDb()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        Db = NewContext();
        Db.Database.EnsureCreated();
    }

    /// <summary>Added for the tax tests: contexts of another type on the same in-memory database.</summary>
    public SqliteConnection Connection => _connection;

    /// <summary>The context handed to the code under test.</summary>
    public RiaDbContext Db { get; }

    /// <summary>A fresh context on the same database, for asserting what was really saved.</summary>
    public RiaDbContext NewContext() =>
        new(new DbContextOptionsBuilder<RiaDbContext>().UseSqlite(_connection).Options);

    public RiaReadModel ReadModel(IModelCatalogue? catalogue = null) =>
        new(Db, catalogue is null ? [] : [catalogue]);

    public void Dispose()
    {
        Db.Dispose();
        _connection.Dispose();
    }
}

public static class TestUsers
{
    public static IUserAccessor Admin(int id) => Create(id, $"admin{id}", Roles.Admin);

    public static IUserAccessor Trader(int id) => Create(id, $"trader{id}", Roles.Trader);

    public static IUserAccessor Create(int id, string name, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id.ToString()), new(ClaimTypes.Name, name) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "test", ClaimTypes.Name, ClaimTypes.Role));
        IUserAccessor user = Substitute.For<IUserAccessor>();
        user.UserId.Returns(id);
        user.UserName.Returns(name);
        user.Email.Returns($"{name}@example.com");
        user.User.Returns(principal);
        return user;
    }
}

/// <summary>A small catalogue in the shape of design §4, covering every model kind used by the demo.</summary>
public static class TestCatalogue
{
    public static IReadOnlyList<CatalogueModel> Models() =>
    [
        Model("core-balanced", "Core Balanced", ModelKind.Static, Static(("BTC", 0.50m), ("ETH", 0.25m), ("SOL", 0.10m), ("USDC", 0.15m))),
        Model("core-conservative", "Core Conservative", ModelKind.Static, Static(("BTC", 0.45m), ("ETH", 0.20m), ("USDC", 0.35m))),
        Model(
            "bitcoin-first",
            "Bitcoin First",
            ModelKind.Threshold,
            new ModelDefinition
            {
                Rule = ModelRules.Threshold,
                Weights = new() { ["BTC"] = 0.80m, ["ETH"] = 0.20m },
                Rebalance = new RebalancePolicy { Band = 0.05m, Calendar = "daily" },
            }
        ),
        Model(
            "top10-cap",
            "Digital Asset Top 10",
            ModelKind.Index,
            new ModelDefinition
            {
                Rule = ModelRules.Index,
                Index = new IndexRules { Count = 10, Weighting = "cap", CapWeight = 0.25m },
            }
        ),
        Model(
            "btc-basis-yield",
            "BTC Basis Yield",
            ModelKind.SpotPerp,
            new ModelDefinition
            {
                Weights = new() { ["BTC"] = 0.95m, ["USDC"] = 0.05m },
                Perp = new PerpSleeve { Mode = "basis", Assets = ["BTC"], HedgeRatio = 1m },
            },
            derivatives: true
        ),
        Model(
            "btc-covered-call",
            "BTC Covered Call",
            ModelKind.Options,
            new ModelDefinition
            {
                Weights = new() { ["BTC"] = 1m },
                Options = new OptionSleeve { Strategy = "covered_call", Underlying = "BTC", CallMoneyness = 1.10m, TenorDays = 30 },
            },
            options: true
        ),
        Model(
            "core-tail-hedge",
            "Core Balanced + Tail Hedge",
            ModelKind.Options,
            new ModelDefinition
            {
                Rule = ModelRules.Overlay,
                BaseModelCode = "core-balanced",
                Options = new OptionSleeve { Strategy = "tail_hedge", Underlying = "BTC", PutMoneyness = 0.75m, TenorDays = 90, BudgetPerYear = 0.01m },
            },
            options: true
        ),
    ];

    public static IModelCatalogue Stub(IReadOnlyList<CatalogueModel>? models = null)
    {
        IModelCatalogue catalogue = Substitute.For<IModelCatalogue>();
        catalogue.GetModels().Returns(models ?? Models());
        return catalogue;
    }

    public static ModelDefinition Static(params (string Asset, decimal Weight)[] weights) =>
        new() { Rule = ModelRules.Static, Weights = weights.ToDictionary(w => w.Asset, w => w.Weight) };

    private static CatalogueModel Model(string code, string name, ModelKind kind, ModelDefinition d, bool derivatives = false, bool options = false) =>
        new(code, name, kind, $"{name} (test)", d, derivatives ? ["Binance"] : ["Coinbase"], derivatives, options);
}

/// <summary>Row builders for handler tests.</summary>
public static class Seed
{
    public static RiaFirm Firm(RiaDbContext db, bool isDemo = false, RiaPolicy? policy = null, RiaFirmStatus status = RiaFirmStatus.Active)
    {
        var firm = new RiaFirm
        {
            Name = $"Firm {Guid.NewGuid():N}"[..20],
            Status = status,
            IsDemo = isDemo,
            PolicyJson = RiaJson.Serialize(policy ?? new RiaPolicy { DerivativesAllowed = true, OptionsAllowed = true }),
            CreatedAt = DateTime.UtcNow,
        };
        db.Firms.Add(firm);
        db.SaveChanges();
        return firm;
    }

    public static RiaAccount Account(RiaDbContext db, RiaFirm firm, ExecutionMode mode = ExecutionMode.Paper, bool? isDemo = null)
    {
        var account = new RiaAccount
        {
            FirmId = firm.Id,
            Name = $"Account {Guid.NewGuid():N}"[..24],
            Mode = mode,
            IsDemo = isDemo ?? firm.IsDemo,
            Stage = RiaAccountStage.Funded,
            CreatedAt = DateTime.UtcNow,
        };
        db.Accounts.Add(account);
        db.SaveChanges();
        return account;
    }

    public static RiaAccountWallet Wallet(RiaDbContext db, RiaAccount account, int marketCode, WalletRole role = WalletRole.Spot, int walletId = 0)
    {
        var link = new RiaAccountWallet
        {
            AccountId = account.Id,
            WalletId = walletId == 0 ? 1000 + marketCode * 10 + account.Id : walletId,
            MarketCode = marketCode,
            WalletName = "w",
            Role = role,
            IsActive = true,
            LinkedAt = DateTime.UtcNow,
        };
        db.AccountWallets.Add(link);
        db.SaveChanges();
        return link;
    }

    public static RiaModelVersion Model(RiaDbContext db, string code, ModelDefinition? definition = null, bool approved = true)
    {
        string json = RiaJson.Serialize(definition ?? TestCatalogue.Static(("BTC", 0.6m), ("USDC", 0.4m)));
        var model = new RiaModel { Code = code, Name = code, Kind = ModelKind.Static, CreatedAt = DateTime.UtcNow };
        var version = new RiaModelVersion
        {
            Version = 1,
            Status = approved ? ModelVersionStatus.Approved : ModelVersionStatus.Draft,
            DefinitionJson = json,
            DefinitionHash = DefinitionHash.Compute(json),
            CreatedAt = DateTime.UtcNow,
            ApprovedAt = approved ? DateTime.UtcNow : null,
        };
        model.Versions.Add(version);
        db.Models.Add(model);
        db.SaveChanges();
        if (approved)
        {
            model.CurrentVersionId = version.Id;
            db.SaveChanges();
        }

        return version;
    }

    public static RiaProposal Proposal(
        RiaDbContext db,
        RiaAccount account,
        int versionId,
        int makerUserId,
        ExecutionMode mode = ExecutionMode.Paper,
        ProposalStatus status = ProposalStatus.PendingApproval
    )
    {
        var proposal = new RiaProposal
        {
            AccountId = account.Id,
            ModelVersionId = versionId,
            Kind = ProposalKind.Rebalance,
            Status = status,
            Mode = mode,
            NavUsd = 100_000m,
            RequiredApprovals = ApprovalRules.ForProposal(mode),
            CreatedAt = DateTime.UtcNow,
            CreatedByUserId = makerUserId,
        };
        db.Proposals.Add(proposal);
        db.SaveChanges();
        return proposal;
    }
}
