// Written here, not copied from Katalepsis.
using KatalepsisFT.Infrastructure.Postgres;
using KatalepsisFT.Orbit.DirectIndexing;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Proposals;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Integration.MarketData;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.Engine.MarketData;
using KatalepsisFT.Orbit.Tests.Execution;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NSubstitute;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

/// <summary>
/// A change of a client's rules against an approval of one of the account's proposals, each on its own connection to
/// a real Postgres: the account lock (<see cref="RulesChange.LockAsync"/>) makes one wait for the other. The other
/// tests of the module run on SQLite, which has one connection and so cannot show two requests at once. Needs
/// TEST_DATABASE_URL, like the web tests.
/// </summary>
public sealed class RulesLockPostgresTests : IAsyncLifetime
{
    private static readonly TimeSpan Blocked = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan Finished = TimeSpan.FromSeconds(30);

    private readonly string _serverUrl =
        Environment.GetEnvironmentVariable("TEST_DATABASE_URL")
        ?? throw new InvalidOperationException("Set TEST_DATABASE_URL to a Postgres server where the user may create databases.");

    private readonly string _name = $"orbit_test_{Guid.NewGuid():N}";
    private readonly ExecutionFixture _parts = new();
    private readonly IAccountValuationService _valuation = Substitute.For<IAccountValuationService>();
    private NpgsqlDataSource _source = null!;
    private int _account;
    private int _version;

    public async Task InitializeAsync()
    {
        await OnServerAsync($"create database {_name}");
        _source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(PostgresConnection.FromUrl(_serverUrl)) { Database = _name }.ConnectionString);
        await using RiaDbContext db = NewDb();
        await db.Database.MigrateAsync();

        var firm = new RiaFirm { Name = "Test RIA", Status = RiaFirmStatus.Active, PolicyJson = RiaJson.Serialize(new RiaPolicy { MaxWeightPerAsset = 1m }), CreatedAt = DateTime.UtcNow };
        var model = new RiaModel { Code = "balanced", Name = "Model", CreatedAt = DateTime.UtcNow };
        db.Firms.Add(firm);
        db.Models.Add(model);
        await db.SaveChangesAsync();
        var version = new RiaModelVersion { ModelId = model.Id, Version = 1, Status = ModelVersionStatus.Approved, DefinitionJson = RiaJson.Serialize(ExecutionFixture.Balanced()), CreatedAt = DateTime.UtcNow };
        db.ModelVersions.Add(version);
        var account = new RiaAccount { FirmId = firm.Id, Name = "SMA", Stage = RiaAccountStage.Invested, Mode = ExecutionMode.Paper, CashAsset = "USDT", RestrictionsJson = RiaJson.Serialize(new RiaAccountRestrictions()), CreatedAt = DateTime.UtcNow };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        db.Subscriptions.Add(new RiaSubscription { AccountId = account.Id, ModelId = model.Id, ModelVersionId = version.Id, StartedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        (_account, _version) = (account.Id, version.Id);
    }

    public async Task DisposeAsync()
    {
        _parts.Dispose();
        await _source.DisposeAsync();
        try
        {
            await OnServerAsync($"drop database if exists {_name} with (force)");
        }
        catch (PostgresException)
        {
            // A leftover test database harms nothing.
        }
    }

    private async Task OnServerAsync(string sql)
    {
        await using NpgsqlConnection connection = new(PostgresConnection.FromUrl(_serverUrl));
        await connection.OpenAsync();
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private DbContextOptions<RiaDbContext> Options()
    {
        var builder = new DbContextOptionsBuilder<RiaDbContext>();
        RiaDbContext.Configure(builder, _source);
        return builder.Options;
    }

    private RiaDbContext NewDb() => new(Options());

    private DirectIndexService Service(RiaDbContext db)
    {
        var binance = new BinancePublicClient(new FakeHttpMessageHandler().Factory(), new MemoryCache(new MemoryCacheOptions()), new FixedTimeProvider(DateTimeOffset.UtcNow));
        return new DirectIndexService(db, new AccountData(db), _parts.Evaluator(db, null), binance, _valuation);
    }

    /// <summary>The rule change as its own request: own context, own connection.</summary>
    private async Task<DirectIndexSaveResult> ChangeRulesAsync(RiaDbContext? db = null)
    {
        await using RiaDbContext own = NewDb();
        return await Service(db ?? own).SaveAsync(_account, new DirectIndexInput(["ETH"], null), 9, default);
    }

    /// <summary>The approval as its own request.</summary>
    private async Task<IRequestEvent> ApproveAsync(int proposalId, RiaDbContext? db = null)
    {
        await using RiaDbContext own = NewDb();
        RiaDbContext use = db ?? own;
        return await new ApproveProposalCommandHandler(use, new RiaReadModel(use, []), TestUsers.Admin(2)).Handle(new ApproveProposalCommand(proposalId, "ok"), default);
    }

    /// <summary>A proposal waiting for approval, built under the rules the account has now.</summary>
    private int AddWaitingProposal()
    {
        using RiaDbContext db = NewDb();
        DateTime? stamp = RiaJson.Deserialize<RiaAccountRestrictions>(db.Accounts.Single(a => a.Id == _account).RestrictionsJson).ChangedAt;
        var proposal = new RiaProposal
        {
            AccountId = _account,
            ModelVersionId = _version,
            Kind = ProposalKind.Rebalance,
            Status = ProposalStatus.PendingApproval,
            Mode = ExecutionMode.Paper,
            TargetsJson = RiaJson.Serialize(new ProposalTargets { RulesChangedAt = stamp }),
            CreatedAt = DateTime.UtcNow,
        };
        db.Proposals.Add(proposal);
        db.SaveChanges();
        return proposal.Id;
    }

    private async Task<(RiaAccountRestrictions Rules, ProposalStatus Status, int Approvals, int RuleAudits)> StateAsync(int proposalId)
    {
        await using RiaDbContext db = NewDb();
        return (
            RiaJson.Deserialize<RiaAccountRestrictions>((await db.Accounts.SingleAsync(a => a.Id == _account)).RestrictionsJson),
            (await db.Proposals.SingleAsync(p => p.Id == proposalId)).Status,
            await db.Approvals.CountAsync(a => a.Subject == ApprovalSubject.Proposal && a.SubjectId == proposalId),
            await db.AuditEvents.CountAsync(e => e.Type == "DirectIndexRulesChanged")
        );
    }

    [Fact]
    public async Task A_proposal_inserted_behind_the_rule_change_cannot_be_approved_under_the_old_rules()
    {
        // The interleaving that got through before the lock: the change has read the account's proposals and found
        // none; a generator that started under the old rules now inserts one, and its approval is sent at once.
        int proposal = 0;
        Task<IRequestEvent>? approval = null;
        await using var changing = new ThrowingContext(Options())
        {
            Failure = (call, _) =>
            {
                if (call == 1)
                {
                    proposal = AddWaitingProposal();
                    approval = Task.Run(() => ApproveAsync(proposal));
                    Thread.Sleep(Blocked);
                    approval.IsCompleted.ShouldBeFalse("the approval has to wait for the rule change to finish");
                }

                return null;
            },
        };

        DirectIndexSaveResult change = await ChangeRulesAsync(changing);
        IRequestEvent approved = await approval!.WaitAsync(Finished);

        change.Saved.ShouldBeTrue(change.Problem);
        approved.ShouldBeOfType<ConflictEvent>().GetReason().ShouldBe(RulesChange.ChangedSinceProposal);
        (RiaAccountRestrictions rules, ProposalStatus status, int approvals, int audits) = await StateAsync(proposal);
        rules.ExcludedAssets.ShouldBe(["ETH"]);
        (status, approvals, audits).ShouldBe((ProposalStatus.PendingApproval, 0, 1));
        // and it stays refused: its stamp is that of the old rules
        (await ApproveAsync(proposal)).ShouldBeOfType<ConflictEvent>().GetReason().ShouldBe(RulesChange.ChangedSinceProposal);
    }

    [Fact]
    public async Task A_rule_change_waits_for_an_approval_in_progress_and_then_finds_the_proposal_approved()
    {
        int proposal = AddWaitingProposal();
        Task<DirectIndexSaveResult>? change = null;
        await using var approving = new ThrowingContext(Options())
        {
            Failure = (call, _) =>
            {
                if (call == 1)
                {
                    change = Task.Run(() => ChangeRulesAsync());
                    Thread.Sleep(Blocked);
                    change.IsCompleted.ShouldBeFalse("the rule change has to wait for the approval to finish");
                }

                return null;
            },
        };

        IRequestEvent approved = await ApproveAsync(proposal, approving);
        DirectIndexSaveResult changed = await change!.WaitAsync(Finished);

        approved.ShouldBeOfType<ContentEvent<ProposalDetail>>();
        (changed.Saved, changed.Conflict, changed.Problem).ShouldBe((false, true, RulesChange.InFlight));
        (RiaAccountRestrictions rules, ProposalStatus status, int approvals, int audits) = await StateAsync(proposal);
        rules.ExcludedAssets.ShouldBeEmpty();
        rules.ChangedAt.ShouldBeNull();
        (status, approvals, audits).ShouldBe((ProposalStatus.Approved, 1, 0));
    }

    [Fact]
    public async Task A_rejection_behind_the_rule_change_fails_the_change_and_stays()
    {
        // A rejection does not take the account lock; it is caught by the proposal's revision when the change saves.
        int proposal = AddWaitingProposal();
        await using var changing = new ThrowingContext(Options())
        {
            Failure = (call, _) =>
            {
                if (call == 1)
                {
                    using RiaDbContext other = NewDb();
                    RiaProposal p = other.Proposals.Single(x => x.Id == proposal);
                    p.Status = ProposalStatus.Rejected;
                    p.Revision++;
                    other.SaveChanges();
                }

                return null;
            },
        };

        DirectIndexSaveResult change = await ChangeRulesAsync(changing);

        (change.Saved, change.Conflict, change.Problem).ShouldBe((false, true, RiaConcurrency.ProposalChanged));
        (RiaAccountRestrictions rules, ProposalStatus status, int _, int audits) = await StateAsync(proposal);
        rules.ExcludedAssets.ShouldBeEmpty();
        (status, audits).ShouldBe((ProposalStatus.Rejected, 0));
        await using RiaDbContext db = NewDb();
        (await db.AuditEvents.CountAsync(e => e.Type == "ProposalCancelled")).ShouldBe(0);
    }

    [Fact]
    public async Task The_lock_is_refused_when_the_rules_are_no_longer_those_read()
    {
        await using RiaDbContext db = NewDb();
        string asRead = (await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == _account)).RestrictionsJson;

        (await RulesChange.LockAsync(db, _account, asRead, default)).ShouldBeTrue();
        (await ChangeRulesAsync()).Saved.ShouldBeTrue();
        (await RulesChange.LockAsync(db, _account, asRead, default)).ShouldBeFalse();
        (await RulesChange.LockAsync(db, 999_999, asRead, default)).ShouldBeFalse();
    }
}
