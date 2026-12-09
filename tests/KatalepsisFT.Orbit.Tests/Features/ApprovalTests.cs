// Copied from Katalepsis Horizen.Ria.Tests/Features/ApprovalTests.cs at commit 9847e4f.
using System.Security.Cryptography;
using System.Text;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Models;
using KatalepsisFT.Orbit.Features.Proposals;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

public class ProposalApprovalTests : IDisposable
{
    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    private Task<IRequestEvent> Approve(int id, IUserAccessor user) =>
        new ApproveProposalCommandHandler(_t.Db, _t.ReadModel(), user).Handle(new ApproveProposalCommand(id, "ok"), default);

    private (RiaAccount Account, int VersionId) Setup(ExecutionMode mode)
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaAccount account = Seed.Account(_t.Db, firm, mode);
        RiaModelVersion version = Seed.Model(_t.Db, $"m-{Guid.NewGuid():N}"[..12]);
        SeedExtras.Subscribe(_t.Db, account, version);
        return (account, version.Id);
    }

    [Fact]
    public async Task Approval_is_refused_when_the_account_changed_its_model_since_generation()
    {
        (RiaAccount account, int versionId) = Setup(ExecutionMode.Paper);
        RiaProposal proposal = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7);
        foreach (RiaSubscription s in _t.Db.Subscriptions.Where(s => s.AccountId == account.Id))
        {
            s.EndedAt = DateTime.UtcNow;
        }

        _t.Db.SaveChanges();
        SeedExtras.Subscribe(_t.Db, account, Seed.Model(_t.Db, "other-model"));

        IRequestEvent result = await Approve(proposal.Id, TestUsers.Trader(8));

        result.ShouldBeOfType<ConflictEvent>().GetReason().ShouldContain("changed its model");
        (await _t.NewContext().Proposals.SingleAsync(p => p.Id == proposal.Id)).Status.ShouldBe(ProposalStatus.PendingApproval);
    }

    [Fact]
    public async Task Approval_is_refused_while_another_proposal_of_the_account_is_in_flight_or_executed_later()
    {
        (RiaAccount account, int versionId) = Setup(ExecutionMode.Paper);
        RiaProposal stale = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7);
        RiaProposal later = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7, status: ProposalStatus.Completed);
        later.CompletedAt = DateTime.UtcNow.AddMinutes(1);
        _t.Db.SaveChanges();

        (await Approve(stale.Id, TestUsers.Trader(8))).ShouldBeOfType<ConflictEvent>().GetReason().ShouldContain("in flight or executed");

        later.Status = ProposalStatus.Executing;
        later.CompletedAt = null;
        _t.Db.SaveChanges();
        (await Approve(stale.Id, TestUsers.Trader(8))).ShouldBeOfType<ConflictEvent>();

        // Halted after partial fills: the holdings changed all the same.
        later.Status = ProposalStatus.Halted;
        later.CompletedAt = DateTime.UtcNow.AddMinutes(1);
        _t.Db.ProposalOrders.Add(
            new RiaProposalOrder
            {
                ProposalId = later.Id,
                Sequence = 1,
                Instrument = InstrumentType.Spot,
                Symbol = "BTC/USDC",
                BaseAsset = "BTC",
                QuoteAsset = "USDC",
                Side = RiaOrderSide.Buy,
                Quantity = 1m,
                FilledQuantity = 0.4m,
                Status = RiaOrderStatus.PartiallyFilled,
            }
        );
        _t.Db.SaveChanges();
        (await Approve(stale.Id, TestUsers.Trader(8))).ShouldBeOfType<ConflictEvent>().GetReason().ShouldContain("in flight or executed");
    }

    [Fact]
    public async Task Maker_may_approve_own_proposal()
    {
        (RiaAccount account, int versionId) = Setup(ExecutionMode.Paper);
        RiaProposal proposal = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7);

        IRequestEvent result = await Approve(proposal.Id, TestUsers.Trader(7));

        ProposalDetail detail = result.ShouldBeOfType<ContentEvent<ProposalDetail>>().GetData();
        detail.Status.ShouldBe(ProposalStatus.Approved);
        detail.ApprovalCount.ShouldBe(1);
        (await _t.NewContext().Approvals.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Paper_proposal_is_approved_by_one_checker()
    {
        (RiaAccount account, int versionId) = Setup(ExecutionMode.Paper);
        RiaProposal proposal = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7);

        IRequestEvent result = await Approve(proposal.Id, TestUsers.Trader(8));

        ProposalDetail detail = result.ShouldBeOfType<ContentEvent<ProposalDetail>>().GetData();
        detail.Status.ShouldBe(ProposalStatus.Approved);
        detail.ApprovalCount.ShouldBe(1);
        detail.RequiredApprovals.ShouldBe(1);
        RiaProposal saved = await _t.NewContext().Proposals.SingleAsync(p => p.Id == proposal.Id);
        saved.ApprovedAt.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(ExecutionMode.Testnet)]
    [InlineData(ExecutionMode.Live)]
    public async Task Testnet_and_live_proposals_need_one_approval(ExecutionMode mode)
    {
        (RiaAccount account, int versionId) = Setup(mode);
        RiaProposal proposal = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7, mode);

        ProposalDetail first = (await Approve(proposal.Id, TestUsers.Trader(8))).ShouldBeOfType<ContentEvent<ProposalDetail>>().GetData();
        first.Status.ShouldBe(ProposalStatus.Approved);
        first.ApprovalCount.ShouldBe(1);
        first.RequiredApprovals.ShouldBe(1);

        (await Approve(proposal.Id, TestUsers.Admin(9))).ShouldBeOfType<ConflictEvent>();
        (await _t.NewContext().Approvals.CountAsync(a => a.SubjectId == proposal.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task Proposals_written_under_the_old_two_person_rule_need_one_approval()
    {
        (RiaAccount account, int versionId) = Setup(ExecutionMode.Live);
        RiaProposal proposal = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7, ExecutionMode.Live);
        proposal.RequiredApprovals = 2;
        await _t.Db.SaveChangesAsync();

        ProposalDetail detail = (await Approve(proposal.Id, TestUsers.Trader(8))).ShouldBeOfType<ContentEvent<ProposalDetail>>().GetData();

        detail.Status.ShouldBe(ProposalStatus.Approved);
        detail.RequiredApprovals.ShouldBe(1);
    }

    [Fact]
    public async Task Paper_proposal_cannot_be_approved_once_a_wallet_is_linked()
    {
        (RiaAccount account, int versionId) = Setup(ExecutionMode.Paper);
        RiaProposal proposal = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7);
        Seed.Wallet(_t.Db, account, marketCode: 7);

        IRequestEvent result = await Approve(proposal.Id, TestUsers.Trader(8));

        result.ShouldBeOfType<ConflictEvent>().GetReason().ShouldContain("Testnet or Live");
        (await _t.NewContext().Proposals.SingleAsync(p => p.Id == proposal.Id)).Status.ShouldBe(ProposalStatus.PendingApproval);
    }

    [Fact]
    public async Task Approval_is_refused_when_the_account_mode_changed_since_generation()
    {
        (RiaAccount account, int versionId) = Setup(ExecutionMode.Testnet);
        RiaProposal proposal = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7, ExecutionMode.Paper);

        (await Approve(proposal.Id, TestUsers.Trader(8))).ShouldBeOfType<ConflictEvent>();
    }

    [Fact]
    public async Task Maker_may_reject_own_proposal()
    {
        (RiaAccount account, int versionId) = Setup(ExecutionMode.Paper);
        RiaProposal proposal = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7);
        var maker = new RejectProposalCommandHandler(_t.Db, _t.ReadModel(), TestUsers.Trader(7));

        ProposalDetail detail = (await maker.Handle(new RejectProposalCommand(proposal.Id, "no"), default))
            .ShouldBeOfType<ContentEvent<ProposalDetail>>()
            .GetData();

        detail.Status.ShouldBe(ProposalStatus.Rejected);
        detail.Approvals.Single().Decision.ShouldBe(ApprovalDecision.Rejected);
        (await Approve(proposal.Id, TestUsers.Trader(9))).ShouldBeOfType<ConflictEvent>();
    }

    [Theory]
    [InlineData(ProposalStatus.PendingApproval, true)]
    [InlineData(ProposalStatus.Approved, true)]
    [InlineData(ProposalStatus.Executing, false)]
    [InlineData(ProposalStatus.Completed, false)]
    [InlineData(ProposalStatus.Rejected, false)]
    public async Task Cancel_is_allowed_only_before_execution_starts(ProposalStatus status, bool allowed)
    {
        (RiaAccount account, int versionId) = Setup(ExecutionMode.Paper);
        RiaProposal proposal = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7, status: status);
        var handler = new CancelProposalCommandHandler(_t.Db, _t.ReadModel(), TestUsers.Trader(7));

        IRequestEvent result = await handler.Handle(new CancelProposalCommand(proposal.Id, "changed my mind"), default);

        RiaProposal saved = await _t.NewContext().Proposals.SingleAsync(p => p.Id == proposal.Id);
        if (allowed)
        {
            result.ShouldBeOfType<ContentEvent<ProposalDetail>>().GetData().Status.ShouldBe(ProposalStatus.Cancelled);
            saved.Status.ShouldBe(ProposalStatus.Cancelled);
            (await _t.NewContext().AuditEvents.AnyAsync(e => e.Type == "ProposalCancelled" && e.SubjectId == proposal.Id)).ShouldBeTrue();
        }
        else
        {
            result.ShouldBeOfType<ConflictEvent>();
            saved.Status.ShouldBe(status);
        }
    }

    [Fact]
    public async Task Every_approval_is_audited()
    {
        (RiaAccount account, int versionId) = Setup(ExecutionMode.Paper);
        RiaProposal proposal = Seed.Proposal(_t.Db, account, versionId, makerUserId: 7);

        await Approve(proposal.Id, TestUsers.Trader(8));

        List<string> types = await _t.NewContext().AuditEvents.Where(e => e.SubjectId == proposal.Id).Select(e => e.Type).ToListAsync();
        types.ShouldBe(["ProposalApprovalRecorded", "ProposalApproved"], ignoreOrder: true);
    }
}

public class ModelVersionApprovalTests : IDisposable
{
    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    private Task<IRequestEvent> Decide(int modelId, int versionId, VersionAction action, IUserAccessor user) =>
        new DecideModelVersionCommandHandler(_t.Db, _t.ReadModel(), user).Handle(
            new DecideModelVersionCommand(modelId, versionId, action, null),
            default
        );

    private async Task<ModelDetail> CreateModelAsync(IUserAccessor author)
    {
        var input = new CreateModelInput("my-model", "My Model", ModelKind.Static, "test", TestCatalogue.Static(("BTC", 0.7m), ("USDC", 0.3m)));
        IRequestEvent result = await new CreateModelCommandHandler(_t.Db, _t.ReadModel(), author).Handle(new CreateModelCommand(input), default);
        return result.ShouldBeOfType<ContentEvent<ModelDetail>>().GetData();
    }

    [Fact]
    public async Task New_model_starts_as_draft_v1_with_the_sha256_of_its_definition()
    {
        ModelDetail model = await CreateModelAsync(TestUsers.Admin(1));

        ModelVersionDto v1 = model.Versions.ShouldHaveSingleItem();
        v1.Version.ShouldBe(1);
        v1.Status.ShouldBe(ModelVersionStatus.Draft);
        model.CurrentVersion.ShouldBeNull();
        RiaModelVersion saved = await _t.NewContext().ModelVersions.SingleAsync();
        string expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(saved.DefinitionJson))).ToLowerInvariant();
        saved.DefinitionHash.ShouldBe(expected);
        saved.DefinitionHash.ShouldMatch("^[0-9a-f]{64}$");
    }

    [Fact]
    public async Task Version_needs_one_admin_approval_then_becomes_current_and_retires_the_previous()
    {
        ModelDetail model = await CreateModelAsync(TestUsers.Admin(1));
        int v1 = model.Versions[0].Id;

        (await Decide(model.Id, v1, VersionAction.Submit, TestUsers.Admin(1))).ShouldBeOfType<ContentEvent<ModelDetail>>();
        (await Decide(model.Id, v1, VersionAction.Approve, TestUsers.Trader(5))).ShouldBeOfType<ForbidEvent>();

        // The author may approve their own version.
        ModelDetail approved = (await Decide(model.Id, v1, VersionAction.Approve, TestUsers.Admin(1)))
            .ShouldBeOfType<ContentEvent<ModelDetail>>()
            .GetData();
        approved.CurrentVersion.ShouldBe(1);
        approved.Status.ShouldBe(ModelVersionStatus.Approved);
        approved.Versions[0].Approvals.Count.ShouldBe(1);
        (await Decide(model.Id, v1, VersionAction.Approve, TestUsers.Admin(2))).ShouldBeOfType<ConflictEvent>();

        // v2 by another admin, approved by one Admin: v1 is retired.
        var newVersion = new CreateModelVersionCommandHandler(_t.Db, _t.ReadModel(), TestUsers.Admin(2));
        ModelDetail withV2 = (
            await newVersion.Handle(new CreateModelVersionCommand(model.Id, TestCatalogue.Static(("BTC", 0.6m), ("USDC", 0.4m)), "lower BTC"), default)
        )
            .ShouldBeOfType<ContentEvent<ModelDetail>>()
            .GetData();
        int v2 = withV2.Versions.Single(v => v.Version == 2).Id;
        await Decide(model.Id, v2, VersionAction.Submit, TestUsers.Admin(2));
        ModelDetail final = (await Decide(model.Id, v2, VersionAction.Approve, TestUsers.Admin(3)))
            .ShouldBeOfType<ContentEvent<ModelDetail>>()
            .GetData();

        final.CurrentVersion.ShouldBe(2);
        final.Versions.Single(v => v.Version == 1).Status.ShouldBe(ModelVersionStatus.Retired);
        final.Versions.Single(v => v.Version == 2).Status.ShouldBe(ModelVersionStatus.Approved);
        final.Definition.Weights["BTC"].ShouldBe(0.6m);
    }

    [Fact]
    public async Task Rejected_version_is_retired_and_never_becomes_current()
    {
        ModelDetail model = await CreateModelAsync(TestUsers.Admin(1));
        int v1 = model.Versions[0].Id;
        await Decide(model.Id, v1, VersionAction.Submit, TestUsers.Admin(1));

        (await Decide(model.Id, v1, VersionAction.Reject, TestUsers.Trader(5))).ShouldBeOfType<ForbidEvent>();
        ModelDetail rejected = (await Decide(model.Id, v1, VersionAction.Reject, TestUsers.Admin(1)))
            .ShouldBeOfType<ContentEvent<ModelDetail>>()
            .GetData();

        rejected.Versions[0].Status.ShouldBe(ModelVersionStatus.Retired);
        rejected.CurrentVersion.ShouldBeNull();
        (await Decide(model.Id, v1, VersionAction.Approve, TestUsers.Admin(3))).ShouldBeOfType<ConflictEvent>();
    }

    [Fact]
    public async Task Draft_versions_cannot_be_approved_and_a_second_draft_is_refused()
    {
        ModelDetail model = await CreateModelAsync(TestUsers.Admin(1));

        (await Decide(model.Id, model.Versions[0].Id, VersionAction.Approve, TestUsers.Admin(2))).ShouldBeOfType<ConflictEvent>();
        var newVersion = new CreateModelVersionCommandHandler(_t.Db, _t.ReadModel(), TestUsers.Admin(2));
        (await newVersion.Handle(new CreateModelVersionCommand(model.Id, TestCatalogue.Static(("BTC", 1m)), null), default))
            .ShouldBeOfType<ConflictEvent>();
    }

    [Theory]
    [InlineData("BTC", 0.7, "USDC", 0.2)]
    [InlineData("BTC", 1.2, "USDC", -0.2)]
    public async Task Invalid_definitions_are_refused(string a, double wa, string b, double wb)
    {
        var input = new CreateModelInput("bad-model", "Bad", ModelKind.Static, null, TestCatalogue.Static((a, (decimal)wa), (b, (decimal)wb)));

        IRequestEvent result = await new CreateModelCommandHandler(_t.Db, _t.ReadModel(), TestUsers.Admin(1)).Handle(new CreateModelCommand(input), default);

        result.ShouldBeOfType<InvalidEvent>();
    }

    [Fact]
    public async Task Naked_option_strategies_are_refused()
    {
        ModelDefinition d = TestCatalogue.Static(("USDC", 1m));
        d.Options = new OptionSleeve { Strategy = "short_strangle" };

        IRequestEvent result = await new CreateModelCommandHandler(_t.Db, _t.ReadModel(), TestUsers.Admin(1)).Handle(
            new CreateModelCommand(new CreateModelInput("strangle", "Strangle", ModelKind.Options, null, d)),
            default
        );

        result.ShouldBeOfType<InvalidEvent>();
    }
}
