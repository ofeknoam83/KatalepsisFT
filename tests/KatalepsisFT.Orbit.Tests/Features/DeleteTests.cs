// Copied from Katalepsis Horizen.Ria.Tests/Features/DeleteTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Firms;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

public class DeleteTests : IDisposable
{
    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    private Task<IRequestEvent> DeleteAccount(int id) => new DeleteAccountCommandHandler(_t.Db, TestUsers.Admin(1)).Handle(new DeleteAccountCommand(id), default);

    private Task<IRequestEvent> DeleteFirm(int id) => new DeleteFirmCommandHandler(_t.Db, TestUsers.Admin(1)).Handle(new DeleteFirmCommand(id), default);

    /// <summary>An account with a wallet link, subscription, snapshot, paper holding, proposal with orders and fills, approvals, halt and audit rows.</summary>
    private (RiaAccount Account, RiaProposal Proposal) SeedTenant(
        RiaFirm firm,
        ProposalStatus status = ProposalStatus.Completed,
        RiaOrderStatus childStatus = RiaOrderStatus.Filled
    )
    {
        RiaAccount account = Seed.Account(_t.Db, firm);
        Seed.Wallet(_t.Db, account, marketCode: 0);
        RiaModelVersion version = Seed.Model(_t.Db, $"m-{Guid.NewGuid():N}"[..12]);
        _t.Db.Subscriptions.Add(new RiaSubscription { AccountId = account.Id, ModelId = version.ModelId, ModelVersionId = version.Id, StartedAt = DateTime.UtcNow });
        _t.Db.PositionSnapshots.Add(
            new RiaPositionSnapshot { AccountId = account.Id, AsOf = DateTime.UtcNow.Date, NavUsd = 1000m, HoldingsJson = RiaJson.Serialize(new List<HoldingLine>()), Source = "Test" }
        );
        _t.Db.PaperHoldings.Add(new RiaPaperHolding { AccountId = account.Id, Instrument = InstrumentType.Spot, Symbol = "BTC", Quantity = 1m, UpdatedAt = DateTime.UtcNow });
        RiaProposal proposal = Seed.Proposal(_t.Db, account, version.Id, makerUserId: 5, status: status);
        var order = new RiaProposalOrder { ProposalId = proposal.Id, Sequence = 1, Symbol = "BTC/USDC", BaseAsset = "BTC", QuoteAsset = "USDC", Quantity = 1m };
        var child = new RiaOrder { ClientOrderId = $"RIA-{Guid.NewGuid():N}", Quantity = 1m, PlacedAt = DateTime.UtcNow, Status = childStatus };
        child.Fills.Add(new RiaFill { Quantity = 1m, Price = 100m, TradeTime = DateTime.UtcNow });
        order.ChildOrders.Add(child);
        _t.Db.ProposalOrders.Add(order);
        _t.Db.Approvals.Add(
            new RiaApproval { Subject = ApprovalSubject.Proposal, SubjectId = proposal.Id, UserId = 6, UserName = "checker", Decision = ApprovalDecision.Approved, CreatedAt = DateTime.UtcNow }
        );
        _t.Db.Approvals.Add(
            new RiaApproval { Subject = ApprovalSubject.LiveModeSwitch, SubjectId = account.Id, UserId = 6, UserName = "checker", Decision = ApprovalDecision.Approved, CreatedAt = DateTime.UtcNow }
        );
        _t.Db.Halts.Add(new RiaHalt { Scope = HaltScope.Account, AccountId = account.Id, Reason = "test", CreatedAt = DateTime.UtcNow, CreatedByUserId = 5 });
        RiaAudit.Add(_t.Db, "AccountCreated", AuditTypes.Account, account.Id, 5);
        RiaAudit.Add(_t.Db, "ProposalGenerated", AuditTypes.Proposal, proposal.Id, 5);
        _t.Db.SaveChanges();
        _t.Db.ChangeTracker.Clear();
        return (account, proposal);
    }

    private async Task<Dictionary<string, int>> RowsAsync(int accountId, int proposalId)
    {
        await using RiaDbContext db = _t.NewContext();
        return new Dictionary<string, int>
        {
            ["Account"] = await db.Accounts.CountAsync(a => a.Id == accountId),
            ["Wallets"] = await db.AccountWallets.CountAsync(w => w.AccountId == accountId),
            ["Subscriptions"] = await db.Subscriptions.CountAsync(s => s.AccountId == accountId),
            ["Snapshots"] = await db.PositionSnapshots.CountAsync(s => s.AccountId == accountId),
            ["PaperHoldings"] = await db.PaperHoldings.CountAsync(h => h.AccountId == accountId),
            ["Proposal"] = await db.Proposals.CountAsync(p => p.Id == proposalId),
            ["ProposalOrders"] = await db.ProposalOrders.CountAsync(o => o.ProposalId == proposalId),
            ["Orders"] = await db.Orders.CountAsync(o => o.ProposalOrder!.ProposalId == proposalId),
            ["Fills"] = await db.Fills.CountAsync(f => f.Order!.ProposalOrder!.ProposalId == proposalId),
            ["ProposalApprovals"] = await db.Approvals.CountAsync(a => a.Subject == ApprovalSubject.Proposal && a.SubjectId == proposalId),
            ["LiveApprovals"] = await db.Approvals.CountAsync(a => a.Subject == ApprovalSubject.LiveModeSwitch && a.SubjectId == accountId),
            ["Halts"] = await db.Halts.CountAsync(h => h.AccountId == accountId),
        };
    }

    [Fact]
    public async Task Deleting_an_account_removes_every_dependent_row_and_keeps_the_audit_trail()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        (RiaAccount account, RiaProposal proposal) = SeedTenant(firm);
        (RiaAccount other, RiaProposal otherProposal) = SeedTenant(firm);
        (await RowsAsync(account.Id, proposal.Id)).Values.ShouldAllBe(n => n == 1);

        IRequestEvent result = await DeleteAccount(account.Id);

        result.ShouldBeOfType<NoContentEvent>();
        (await RowsAsync(account.Id, proposal.Id)).Values.ShouldAllBe(n => n == 0);
        (await RowsAsync(other.Id, otherProposal.Id)).Values.ShouldAllBe(n => n == 1);
        await using RiaDbContext db = _t.NewContext();
        (await db.Firms.AnyAsync(f => f.Id == firm.Id)).ShouldBeTrue();
        (await db.Models.CountAsync()).ShouldBe(2);
        List<string> audits = await db.AuditEvents.Where(e => e.SubjectType == AuditTypes.Account && e.SubjectId == account.Id).Select(e => e.Type).ToListAsync();
        audits.ShouldBe(["AccountCreated", "AccountDeleted"], ignoreOrder: true);
        (await db.AuditEvents.AnyAsync(e => e.SubjectType == AuditTypes.Proposal && e.SubjectId == proposal.Id)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(ProposalStatus.Approved)]
    [InlineData(ProposalStatus.Executing)]
    public async Task Deleting_an_account_is_refused_while_a_proposal_has_orders_in_flight(ProposalStatus status)
    {
        (RiaAccount account, RiaProposal proposal) = SeedTenant(Seed.Firm(_t.Db), status);

        IRequestEvent result = await DeleteAccount(account.Id);

        result.ShouldBeOfType<ConflictEvent>();
        (await RowsAsync(account.Id, proposal.Id)).Values.ShouldAllBe(n => n == 1);
        (await _t.NewContext().AuditEvents.AnyAsync(e => e.Type == "AccountDeleted")).ShouldBeFalse();
    }

    [Theory]
    [InlineData(ProposalStatus.PendingApproval)]
    [InlineData(ProposalStatus.Rejected)]
    [InlineData(ProposalStatus.Cancelled)]
    [InlineData(ProposalStatus.Failed)]
    public async Task Proposals_that_are_not_in_flight_do_not_block_a_delete(ProposalStatus status)
    {
        (RiaAccount account, _) = SeedTenant(Seed.Firm(_t.Db), status);

        (await DeleteAccount(account.Id)).ShouldBeOfType<NoContentEvent>();
    }

    [Theory]
    [InlineData(ProposalStatus.Failed, RiaOrderStatus.Working)]
    [InlineData(ProposalStatus.PartiallyCompleted, RiaOrderStatus.PartiallyFilled)]
    [InlineData(ProposalStatus.Cancelled, RiaOrderStatus.Pending)]
    public async Task A_child_order_still_open_on_the_venue_blocks_a_delete_whatever_the_proposal_status(ProposalStatus status, RiaOrderStatus childStatus)
    {
        (RiaAccount account, RiaProposal proposal) = SeedTenant(Seed.Firm(_t.Db), status, childStatus);

        IRequestEvent result = await DeleteAccount(account.Id);

        result.ShouldBeOfType<ConflictEvent>().GetReason().ShouldContain("open on the venue");
        (await RowsAsync(account.Id, proposal.Id)).Values.ShouldAllBe(n => n == 1);
    }

    [Fact]
    public async Task Deleting_a_firm_removes_its_accounts_and_leaves_other_firms_alone()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        (RiaAccount first, RiaProposal firstProposal) = SeedTenant(firm);
        (RiaAccount second, RiaProposal secondProposal) = SeedTenant(firm);
        RiaFirm otherFirm = Seed.Firm(_t.Db);
        (RiaAccount other, RiaProposal otherProposal) = SeedTenant(otherFirm);
        RiaAudit.Add(_t.Db, "FirmCreated", AuditTypes.Firm, firm.Id, 5);
        await _t.Db.SaveChangesAsync();

        IRequestEvent result = await DeleteFirm(firm.Id);

        result.ShouldBeOfType<NoContentEvent>();
        (await RowsAsync(first.Id, firstProposal.Id)).Values.ShouldAllBe(n => n == 0);
        (await RowsAsync(second.Id, secondProposal.Id)).Values.ShouldAllBe(n => n == 0);
        (await RowsAsync(other.Id, otherProposal.Id)).Values.ShouldAllBe(n => n == 1);
        await using RiaDbContext db = _t.NewContext();
        (await db.Firms.AnyAsync(f => f.Id == firm.Id)).ShouldBeFalse();
        (await db.Firms.AnyAsync(f => f.Id == otherFirm.Id)).ShouldBeTrue();
        List<string> audits = await db.AuditEvents.Where(e => e.SubjectType == AuditTypes.Firm && e.SubjectId == firm.Id).Select(e => e.Type).ToListAsync();
        audits.ShouldBe(["FirmCreated", "FirmDeleted"], ignoreOrder: true);
    }

    [Fact]
    public async Task Deleting_a_firm_is_refused_while_any_of_its_accounts_has_orders_in_flight()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        (RiaAccount idle, RiaProposal idleProposal) = SeedTenant(firm);
        (RiaAccount busy, RiaProposal busyProposal) = SeedTenant(firm, ProposalStatus.Executing);

        IRequestEvent result = await DeleteFirm(firm.Id);

        result.ShouldBeOfType<ConflictEvent>();
        (await RowsAsync(idle.Id, idleProposal.Id)).Values.ShouldAllBe(n => n == 1);
        (await RowsAsync(busy.Id, busyProposal.Id)).Values.ShouldAllBe(n => n == 1);
        (await _t.NewContext().Firms.AnyAsync(f => f.Id == firm.Id)).ShouldBeTrue();
    }

    [Fact]
    public async Task Deleting_a_firm_without_accounts_works_and_unknown_ids_are_not_found()
    {
        RiaFirm firm = Seed.Firm(_t.Db);

        (await DeleteFirm(firm.Id)).ShouldBeOfType<NoContentEvent>();
        (await DeleteFirm(firm.Id)).ShouldBeOfType<NotFoundEvent>();
        (await DeleteAccount(999)).ShouldBeOfType<NotFoundEvent>();
    }
}
