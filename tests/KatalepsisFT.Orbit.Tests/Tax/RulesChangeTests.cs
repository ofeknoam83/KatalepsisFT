// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.DirectIndexing;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Accounts;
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
using NSubstitute;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

/// <summary>What changing a client's rules does to the account's proposals, from the direct-index card.</summary>
public class RulesChangeTests : IDisposable
{
    private readonly ExecutionFixture _fixture = new();
    private readonly IAccountValuationService _valuation = Substitute.For<IAccountValuationService>();

    public void Dispose() => _fixture.Dispose();

    private DirectIndexService Service(RiaDbContext db)
    {
        var binance = new BinancePublicClient(new FakeHttpMessageHandler().Factory(), new MemoryCache(new MemoryCacheOptions()), new FixedTimeProvider(DateTimeOffset.UtcNow));
        return new DirectIndexService(db, new AccountData(db), _fixture.Evaluator(db, null), binance, _valuation);
    }

    private async Task<DirectIndexSaveResult> SaveAsync(int id, DirectIndexInput input, RiaDbContext? db = null)
    {
        await using RiaDbContext own = _fixture.NewDb();
        return await Service(db ?? own).SaveAsync(id, input, 9, default);
    }

    private static DirectIndexInput Exclude(params string[] assets) => new([.. assets], null);

    private int Seed(out int versionId)
    {
        int id = _fixture.SeedAccount(ExecutionFixture.Balanced(), cashAsset: "USDT");
        using RiaDbContext db = _fixture.NewDb();
        versionId = db.Subscriptions.Single(s => s.AccountId == id).ModelVersionId;
        return id;
    }

    private int AddProposal(int accountId, int versionId, ProposalStatus status)
    {
        using RiaDbContext db = _fixture.NewDb();
        var proposal = new RiaProposal { AccountId = accountId, ModelVersionId = versionId, Kind = ProposalKind.Rebalance, Status = status, CreatedAt = DateTime.UtcNow };
        db.Proposals.Add(proposal);
        db.SaveChanges();
        return proposal.Id;
    }

    private RiaAccountRestrictions Rules(int accountId)
    {
        using RiaDbContext db = _fixture.NewDb();
        return RiaJson.Deserialize<RiaAccountRestrictions>(db.Accounts.Single(a => a.Id == accountId).RestrictionsJson);
    }

    private int Audits(string type)
    {
        using RiaDbContext db = _fixture.NewDb();
        return db.AuditEvents.Count(e => e.Type == type);
    }

    [Fact]
    public async Task Saving_the_same_rules_again_changes_nothing()
    {
        int id = Seed(out int version);
        (await SaveAsync(id, Exclude("ETH"))).ShouldBe(DirectIndexSaveResult.Done);
        DateTime? stamp = Rules(id).ChangedAt;
        stamp.ShouldNotBeNull();
        int waiting = AddProposal(id, version, ProposalStatus.PendingApproval);

        (await SaveAsync(id, Exclude(" eth ", "ETH"))).ShouldBe(DirectIndexSaveResult.Done);

        Rules(id).ChangedAt.ShouldBe(stamp);
        Audits("DirectIndexRulesChanged").ShouldBe(1);
        await using RiaDbContext db = _fixture.NewDb();
        RiaProposal proposal = await db.Proposals.SingleAsync(p => p.Id == waiting);
        (proposal.Status, proposal.Revision, proposal.Error).ShouldBe((ProposalStatus.PendingApproval, 0, null));
    }

    [Theory]
    [InlineData(ProposalStatus.Approved)]
    [InlineData(ProposalStatus.Executing)]
    public async Task Different_rules_are_refused_while_a_proposal_is_approved_or_executing_and_nothing_changes(ProposalStatus status)
    {
        int id = Seed(out int version);
        AddProposal(id, version, status);
        int waiting = AddProposal(id, version, ProposalStatus.PendingApproval);

        DirectIndexSaveResult result = await SaveAsync(id, Exclude("ETH"));

        result.Conflict.ShouldBeTrue();
        result.Saved.ShouldBeFalse();
        result.Problem.ShouldNotBeNull().ShouldStartWith("A proposal of this account is approved or executing");
        Rules(id).ExcludedAssets.ShouldBeEmpty();
        Rules(id).ChangedAt.ShouldBeNull();
        Audits("DirectIndexRulesChanged").ShouldBe(0);
        await using RiaDbContext db = _fixture.NewDb();
        (await db.Proposals.SingleAsync(p => p.Id == waiting)).Status.ShouldBe(ProposalStatus.PendingApproval);
    }

    [Fact]
    public async Task Waiting_proposals_are_cancelled_in_the_same_save_and_the_audit_lists_them()
    {
        int id = Seed(out int version);
        int draft = AddProposal(id, version, ProposalStatus.Draft);
        int pending = AddProposal(id, version, ProposalStatus.PendingApproval);
        int done = AddProposal(id, version, ProposalStatus.Completed);
        int rejected = AddProposal(id, version, ProposalStatus.Rejected);

        (await SaveAsync(id, Exclude("ETH"))).Saved.ShouldBeTrue();

        await using RiaDbContext db = _fixture.NewDb();
        foreach (int cancelled in new[] { draft, pending })
        {
            RiaProposal p = await db.Proposals.SingleAsync(x => x.Id == cancelled);
            (p.Status, p.Revision, p.Error).ShouldBe((ProposalStatus.Cancelled, 1, "Cancelled: the client's rules changed."));
            (await db.AuditEvents.AnyAsync(e => e.Type == "ProposalCancelled" && e.SubjectId == cancelled && e.PayloadJson.Contains("RulesChanged"))).ShouldBeTrue();
        }

        (await db.Proposals.SingleAsync(x => x.Id == done)).Status.ShouldBe(ProposalStatus.Completed);
        (await db.Proposals.SingleAsync(x => x.Id == rejected)).Status.ShouldBe(ProposalStatus.Rejected);
        (await db.AuditEvents.CountAsync(e => e.Type == "ProposalCancelled")).ShouldBe(2);
        RiaAuditEvent changed = await db.AuditEvents.SingleAsync(e => e.Type == "DirectIndexRulesChanged");
        System.Text.Json.JsonDocument.Parse(changed.PayloadJson).RootElement.GetProperty("cancelledProposals").EnumerateArray().Select(x => x.GetInt32()).OrderBy(x => x).ShouldBe(new[] { draft, pending }.OrderBy(x => x));
        Rules(id).ExcludedAssets.ShouldBe(["ETH"]);
        Rules(id).ChangedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_proposal_changed_behind_the_save_gives_a_conflict_and_stores_nothing()
    {
        int id = Seed(out int version);
        int pending = AddProposal(id, version, ProposalStatus.PendingApproval);
        var db = new ThrowingContext(new DbContextOptionsBuilder<RiaDbContext>().UseSqlite(_fixture.Connection).Options)
        {
            Failure = (_, _) =>
            {
                // a rejection lands between reading the proposal and saving its cancellation. (An approval cannot: it
                // waits for the account lock. RulesLockPostgresTests shows both on two connections, and that the
                // other request's write stays; here it shares this test's one connection and its transaction.)
                using RiaDbContext other = _fixture.NewDb();
                RiaProposal p = other.Proposals.Single(x => x.Id == pending);
                p.Status = ProposalStatus.Rejected;
                p.Revision++;
                other.SaveChanges();
                return null;
            },
        };

        DirectIndexSaveResult result = await SaveAsync(id, Exclude("ETH"), db);

        result.Conflict.ShouldBeTrue();
        result.Problem.ShouldBe(RiaConcurrency.ProposalChanged);
        Rules(id).ExcludedAssets.ShouldBeEmpty();
        Audits("DirectIndexRulesChanged").ShouldBe(0);
        Audits("ProposalCancelled").ShouldBe(0);
    }

    [Fact]
    public async Task A_closed_account_is_a_conflict_an_unknown_one_not_found_and_bad_input_invalid()
    {
        int id = Seed(out _);
        using (RiaDbContext db = _fixture.NewDb())
        {
            db.Accounts.Single(a => a.Id == id).Stage = RiaAccountStage.Closed;
            db.SaveChanges();
        }

        DirectIndexSaveResult closed = await SaveAsync(id, Exclude("ETH"));
        DirectIndexSaveResult missing = await SaveAsync(9999, Exclude("ETH"));
        DirectIndexSaveResult invalid = await SaveAsync(id, Exclude("BT C"));

        (closed.Conflict, closed.Saved, closed.NotFound).ShouldBe((true, false, false));
        closed.Problem.ShouldBe("The account is closed.");
        missing.ShouldBe(DirectIndexSaveResult.Missing);
        (invalid.Conflict, invalid.Saved, invalid.NotFound).ShouldBe((false, false, false));
        invalid.Problem.ShouldNotBeNull();
    }

    [Fact]
    public async Task The_handler_maps_the_results_to_events()
    {
        int id = Seed(out int version);
        AddProposal(id, version, ProposalStatus.Approved);
        await using RiaDbContext db = _fixture.NewDb();
        var handler = new DirectIndexHandlers(Service(db), TestUsers.Trader(2));

        (await handler.Handle(new SaveDirectIndexCommand(9999, Exclude("ETH")), default)).ShouldBeOfType<NotFoundEvent>();
        (await handler.Handle(new SaveDirectIndexCommand(id, Exclude("BT C")), default)).ShouldBeOfType<InvalidEvent>();
        (await handler.Handle(new SaveDirectIndexCommand(id, Exclude("ETH")), default)).ShouldBeOfType<ConflictEvent>();
    }

    [Fact]
    public async Task A_proposal_that_buys_btc_cannot_be_approved_after_btc_is_excluded()
    {
        int id = _fixture.SeedAccount(ExecutionFixture.Balanced(), cashAsset: "USDT");
        int proposalId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            ProposalGenerationResult generated = await _fixture.ProposalService(db).GenerateAsync(id, ProposalKind.Rebalance, 1, default);
            generated.Success.ShouldBeTrue(generated.Error);
            proposalId = generated.ProposalId!.Value;
            (await db.ProposalOrders.AnyAsync(o => o.ProposalId == proposalId && o.BaseAsset == "BTC" && o.Side == RiaOrderSide.Buy)).ShouldBeTrue();
        }

        (await SaveAsync(id, Exclude("BTC"))).Saved.ShouldBeTrue();

        await using RiaDbContext approving = _fixture.NewDb();
        var handler = new ApproveProposalCommandHandler(approving, new RiaReadModel(approving, []), TestUsers.Admin(2));
        IRequestEvent result = await handler.Handle(new ApproveProposalCommand(proposalId, "ok"), default);

        result.ShouldNotBeOfType<ContentEvent<ProposalDetail>>();
        await using RiaDbContext check = _fixture.NewDb();
        (await check.Proposals.SingleAsync(p => p.Id == proposalId)).Status.ShouldBe(ProposalStatus.Cancelled);
    }
}

/// <summary>The general account form treats a change of restrictions the same way.</summary>
public class AccountUpdateRulesTests : IDisposable
{
    private readonly RiaTestDb _t = new();
    private readonly RiaFirm _firm;
    private readonly RiaAccount _account;
    private readonly int _version;

    public AccountUpdateRulesTests()
    {
        _firm = Seed.Firm(_t.Db);
        _account = Seed.Account(_t.Db, _firm);
        _account.CashAsset = "USDC";
        _account.RestrictionsJson = RiaJson.Serialize(new RiaAccountRestrictions { ExcludedAssets = ["DOGE"], ChangedAt = new DateTime(2026, 5, 5, 0, 0, 0, DateTimeKind.Utc) });
        _t.Db.SaveChanges();
        _version = Seed.Model(_t.Db, "upd-m").Id;
    }

    public void Dispose() => _t.Dispose();

    private AccountInput Input(params string[] excluded) =>
        new(_firm.Id, _account.Name, RiaAccountType.Individual, null, false, false, new RiaAccountRestrictions { ExcludedAssets = [.. excluded] }, "USDC", 0m, 0m, null);

    private Task<IRequestEvent> Update(AccountInput input, RiaDbContext? db = null)
    {
        RiaDbContext context = db ?? _t.NewContext();
        return new SaveAccountCommandHandler(context, new RiaReadModel(context, []), TestUsers.Trader(3)).Handle(new SaveAccountCommand(_account.Id, input), default);
    }

    private int AddProposal(ProposalStatus status)
    {
        RiaProposal p = Seed.Proposal(_t.Db, _account, _version, makerUserId: 1, status: status);
        return p.Id;
    }

    private RiaAccountRestrictions Stored() => RiaJson.Deserialize<RiaAccountRestrictions>(_t.NewContext().Accounts.Single(a => a.Id == _account.Id).RestrictionsJson);

    [Fact]
    public async Task Changed_restrictions_are_refused_while_a_proposal_is_approved_or_executing()
    {
        AddProposal(ProposalStatus.Executing);
        int waiting = AddProposal(ProposalStatus.PendingApproval);

        IRequestEvent result = await Update(Input("DOGE", "ETH"));

        result.ShouldBeOfType<ConflictEvent>().GetReason().ShouldStartWith("A proposal of this account is approved or executing");
        Stored().ExcludedAssets.ShouldBe(["DOGE"]);
        _t.NewContext().Proposals.Single(p => p.Id == waiting).Status.ShouldBe(ProposalStatus.PendingApproval);
    }

    [Fact]
    public async Task Changed_restrictions_cancel_waiting_proposals_and_stamp_the_change()
    {
        int waiting = AddProposal(ProposalStatus.PendingApproval);
        int done = AddProposal(ProposalStatus.Completed);
        DateTime before = DateTime.UtcNow;

        IRequestEvent result = await Update(Input("DOGE", "ETH"));

        result.ShouldBeOfType<ContentEvent<AccountDetail>>();
        RiaAccountRestrictions stored = Stored();
        stored.ExcludedAssets.ShouldBe(["DOGE", "ETH"], ignoreOrder: true);
        stored.ChangedAt.ShouldNotBeNull().ShouldBeInRange(before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
        await using RiaDbContext db = _t.NewContext();
        RiaProposal p = await db.Proposals.SingleAsync(x => x.Id == waiting);
        (p.Status, p.Revision, p.Error).ShouldBe((ProposalStatus.Cancelled, 1, "Cancelled: the client's rules changed."));
        (await db.Proposals.SingleAsync(x => x.Id == done)).Status.ShouldBe(ProposalStatus.Completed);
        (await db.AuditEvents.AnyAsync(e => e.Type == "ProposalCancelled" && e.SubjectId == waiting)).ShouldBeTrue();
    }

    [Fact]
    public async Task An_update_that_leaves_the_restrictions_alone_keeps_the_stamp_and_touches_no_proposal()
    {
        int waiting = AddProposal(ProposalStatus.PendingApproval);
        AccountInput input = Input("doge") with { Custodian = "New custodian" };

        IRequestEvent result = await Update(input);

        result.ShouldBeOfType<ContentEvent<AccountDetail>>();
        Stored().ChangedAt.ShouldBe(new DateTime(2026, 5, 5, 0, 0, 0, DateTimeKind.Utc));
        await using RiaDbContext db = _t.NewContext();
        RiaProposal p = await db.Proposals.SingleAsync(x => x.Id == waiting);
        (p.Status, p.Revision).ShouldBe((ProposalStatus.PendingApproval, 0));
        (await db.Accounts.SingleAsync(a => a.Id == _account.Id)).Custodian.ShouldBe("New custodian");
    }

    [Fact]
    public async Task A_concurrency_failure_while_saving_is_a_conflict()
    {
        int waiting = AddProposal(ProposalStatus.PendingApproval);
        var db = new ThrowingContext(new DbContextOptionsBuilder<RiaDbContext>().UseSqlite(_t.Connection).Options)
        {
            Failure = (_, _) =>
            {
                using RiaDbContext other = _t.NewContext();
                RiaProposal p = other.Proposals.Single(x => x.Id == waiting);
                p.Status = ProposalStatus.Approved;
                p.Revision++;
                other.SaveChanges();
                return null;
            },
        };

        IRequestEvent result = await Update(Input("DOGE", "ETH"), db);

        result.ShouldBeOfType<ConflictEvent>().GetReason().ShouldBe(RiaConcurrency.ProposalChanged);
        Stored().ExcludedAssets.ShouldBe(["DOGE"]);
    }
}
