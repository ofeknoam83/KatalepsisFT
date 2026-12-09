// Copied from Katalepsis Horizen.Ria.Tests/Features/ExecutionHandlerTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Execution;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

/// <summary>Halt / release handlers: validation and bookkeeping live in the handler, the halt itself is delegated to <see cref="IExecutionControl"/>.</summary>
public class ExecutionHandlerTests : IDisposable
{
    private readonly RiaTestDb _t = new();
    private readonly IExecutionControl _control = Substitute.For<IExecutionControl>();

    public void Dispose() => _t.Dispose();

    private Task<IRequestEvent> HaltAccount(int accountId, string? reason, IUserAccessor? user = null, IExecutionControl? control = null) =>
        new HaltAccountCommandHandler(_t.Db, _t.ReadModel(), control ?? _control, user ?? TestUsers.Trader(7)).Handle(new HaltAccountCommand(accountId, reason), default);

    /// <summary>The production control: it owns the halt rows and their audit entries.</summary>
    private ExecutionControl RealControl() => new(_t.Db, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<ExecutionControl>.Instance);

    private Task<IRequestEvent> ResumeAccount(int accountId, string? reason, IUserAccessor? user = null) =>
        new ResumeAccountCommandHandler(_t.Db, _t.ReadModel(), _control, user ?? TestUsers.Trader(7)).Handle(new ResumeAccountCommand(accountId, reason), default);

    private Task<IRequestEvent> HaltModule(string? reason, IUserAccessor? user = null, IExecutionControl? control = null) =>
        new HaltModuleCommandHandler(_t.Db, control ?? _control, user ?? TestUsers.Admin(1)).Handle(new HaltModuleCommand(reason), default);

    private Task<IRequestEvent> Release(int haltId, IUserAccessor user) =>
        new ReleaseHaltCommandHandler(_t.Db, _control, user).Handle(new ReleaseHaltCommand(haltId), default);

    private RiaAccount NewAccount() => Seed.Account(_t.Db, Seed.Firm(_t.Db));

    private RiaHalt OpenHalt(HaltScope scope, int? accountId, int createdBy)
    {
        var halt = new RiaHalt { Scope = scope, AccountId = accountId, Reason = "because", CreatedAt = DateTime.UtcNow, CreatedByUserId = createdBy };
        _t.Db.Halts.Add(halt);
        _t.Db.SaveChanges();
        return halt;
    }

    // ---------------------------------------------------------------- account halt

    [Fact]
    public async Task Halting_an_account_delegates_to_the_execution_control_and_audits_it()
    {
        RiaAccount account = NewAccount();

        IRequestEvent result = await HaltAccount(account.Id, "  client request  ", TestUsers.Trader(7));

        result.ShouldBeOfType<ContentEvent<AccountDetail>>().GetData().Id.ShouldBe(account.Id);
        await _control.Received(1).HaltAsync(HaltScope.Account, account.Id, "client request", 7, Arg.Any<CancellationToken>());
        await _control.DidNotReceiveWithAnyArgs().ReleaseAsync(default, default, default);
        // The control owns the audit row; the handler writes none (a substitute writes nothing, so the trail is empty here).
        (await _t.NewContext().AuditEvents.CountAsync(e => e.Type == "AccountHalted")).ShouldBe(0);
    }

    [Fact]
    public async Task Halting_an_account_through_the_real_control_is_audited_exactly_once()
    {
        RiaAccount account = NewAccount();

        IRequestEvent result = await HaltAccount(account.Id, "  client request  ", TestUsers.Trader(7), RealControl());

        result.ShouldBeOfType<ContentEvent<AccountDetail>>().GetData().IsHalted.ShouldBeTrue();
        RiaAuditEvent audit = await _t.NewContext().AuditEvents.SingleAsync(e => e.Type == "AccountHalted");
        (audit.SubjectType, audit.SubjectId, audit.UserId).ShouldBe((AuditTypes.Account, account.Id, 7));
        audit.PayloadJson.ShouldContain("client request");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Halting_an_account_needs_a_reason(string? reason)
    {
        RiaAccount account = NewAccount();

        (await HaltAccount(account.Id, reason)).ShouldBeOfType<InvalidEvent>();

        await _control.DidNotReceiveWithAnyArgs().HaltAsync(default, default, default!, default, default);
        (await _t.NewContext().AuditEvents.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Halting_an_account_rejects_a_reason_over_a_thousand_characters()
    {
        RiaAccount account = NewAccount();

        (await HaltAccount(account.Id, new string('x', 1001))).ShouldBeOfType<InvalidEvent>();
        (await HaltAccount(account.Id, new string('x', 1000))).ShouldBeOfType<ContentEvent<AccountDetail>>();

        await _control.Received(1).HaltAsync(HaltScope.Account, account.Id, Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Halting_an_unknown_account_is_not_found()
    {
        (await HaltAccount(12345, "reason")).ShouldBeOfType<NotFoundEvent>();

        await _control.DidNotReceiveWithAnyArgs().HaltAsync(default, default, default!, default, default);
    }

    [Fact]
    public async Task Halting_an_already_halted_account_conflicts_whether_flagged_or_backed_by_a_halt_row()
    {
        RiaAccount flagged = NewAccount();
        flagged.IsHalted = true;
        _t.Db.SaveChanges();
        RiaAccount withRow = NewAccount();
        OpenHalt(HaltScope.Account, withRow.Id, 1);

        (await HaltAccount(flagged.Id, "again")).ShouldBeOfType<ConflictEvent>();
        (await HaltAccount(withRow.Id, "again")).ShouldBeOfType<ConflictEvent>();

        await _control.DidNotReceiveWithAnyArgs().HaltAsync(default, default, default!, default, default);
    }

    [Fact]
    public async Task A_released_halt_row_does_not_block_a_new_halt()
    {
        RiaAccount account = NewAccount();
        RiaHalt old = OpenHalt(HaltScope.Account, account.Id, 1);
        old.ReleasedAt = DateTime.UtcNow;
        _t.Db.SaveChanges();

        (await HaltAccount(account.Id, "new reason")).ShouldBeOfType<ContentEvent<AccountDetail>>();

        await _control.Received(1).HaltAsync(HaltScope.Account, account.Id, "new reason", 7, Arg.Any<CancellationToken>());
    }

    // ---------------------------------------------------------------- account resume

    [Fact]
    public async Task Resuming_an_account_releases_each_of_its_open_halts_through_the_control()
    {
        RiaAccount account = NewAccount();
        RiaHalt first = OpenHalt(HaltScope.Account, account.Id, 1);
        RiaHalt second = OpenHalt(HaltScope.Account, account.Id, 2);
        RiaHalt other = OpenHalt(HaltScope.Account, NewAccount().Id, 2);
        RiaHalt module = OpenHalt(HaltScope.Module, null, 2);

        (await ResumeAccount(account.Id, "all clear", TestUsers.Trader(9))).ShouldBeOfType<ContentEvent<AccountDetail>>();

        await _control.Received(1).ReleaseAsync(first.Id, 9, Arg.Any<CancellationToken>());
        await _control.Received(1).ReleaseAsync(second.Id, 9, Arg.Any<CancellationToken>());
        await _control.DidNotReceive().ReleaseAsync(other.Id, Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _control.DidNotReceive().ReleaseAsync(module.Id, Arg.Any<int>(), Arg.Any<CancellationToken>());
        RiaAuditEvent audit = await _t.NewContext().AuditEvents.SingleAsync(e => e.Type == "AccountResumed");
        audit.SubjectId.ShouldBe(account.Id);
        audit.UserId.ShouldBe(9);
    }

    [Fact]
    public async Task The_user_who_halted_an_account_cannot_resume_it()
    {
        RiaAccount account = NewAccount();
        OpenHalt(HaltScope.Account, account.Id, 9);

        (await ResumeAccount(account.Id, "my own halt", TestUsers.Trader(9))).ShouldBeOfType<ForbidEvent>();

        await _control.DidNotReceiveWithAnyArgs().ReleaseAsync(default, default, default);
    }

    [Fact]
    public async Task The_user_who_halted_an_account_cannot_release_that_halt()
    {
        RiaHalt halt = OpenHalt(HaltScope.Account, NewAccount().Id, 9);

        (await Release(halt.Id, TestUsers.Trader(9))).ShouldBeOfType<ForbidEvent>();

        await _control.DidNotReceiveWithAnyArgs().ReleaseAsync(default, default, default);
    }

    [Fact]
    public async Task Resuming_an_account_that_is_not_halted_conflicts()
    {
        RiaAccount account = NewAccount();

        (await ResumeAccount(account.Id, null)).ShouldBeOfType<ConflictEvent>();
        (await ResumeAccount(404, null)).ShouldBeOfType<NotFoundEvent>();

        await _control.DidNotReceiveWithAnyArgs().ReleaseAsync(default, default, default);
    }

    [Fact]
    public async Task Resuming_a_flag_only_halt_clears_the_flag_without_calling_the_control()
    {
        RiaAccount account = NewAccount();
        account.IsHalted = true;
        account.HaltReason = "legacy";
        _t.Db.SaveChanges();

        (await ResumeAccount(account.Id, "ok")).ShouldBeOfType<ContentEvent<AccountDetail>>();

        await _control.DidNotReceiveWithAnyArgs().ReleaseAsync(default, default, default);
        RiaAccount saved = await _t.NewContext().Accounts.SingleAsync(a => a.Id == account.Id);
        saved.IsHalted.ShouldBeFalse();
        saved.HaltReason.ShouldBeNull();
    }

    [Fact]
    public async Task Resuming_rejects_a_reason_over_a_thousand_characters()
    {
        RiaAccount account = NewAccount();
        OpenHalt(HaltScope.Account, account.Id, 1);

        (await ResumeAccount(account.Id, new string('y', 1001))).ShouldBeOfType<InvalidEvent>();

        await _control.DidNotReceiveWithAnyArgs().ReleaseAsync(default, default, default);
    }

    // ---------------------------------------------------------------- module halt

    [Fact]
    public async Task Halting_the_module_delegates_to_the_control_with_no_account_and_audits_it()
    {
        IRequestEvent result = await HaltModule("  exchange outage ", TestUsers.Admin(3));

        result.ShouldBeOfType<ContentEvent<ExecutionStatusDto>>();
        await _control.Received(1).HaltAsync(HaltScope.Module, null, "exchange outage", 3, Arg.Any<CancellationToken>());
        (await _t.NewContext().AuditEvents.CountAsync(e => e.Type == "ModuleHalted")).ShouldBe(0);
    }

    [Fact]
    public async Task Halting_the_module_through_the_real_control_is_audited_exactly_once()
    {
        IRequestEvent result = await HaltModule("  exchange outage ", TestUsers.Admin(3), RealControl());

        result.ShouldBeOfType<ContentEvent<ExecutionStatusDto>>().GetData().ModuleHalted.ShouldBeTrue();
        RiaAuditEvent audit = await _t.NewContext().AuditEvents.SingleAsync(e => e.Type == "ModuleHalted");
        audit.UserId.ShouldBe(3);
        audit.PayloadJson.ShouldContain("exchange outage");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task Halting_the_module_needs_a_reason(string? reason)
    {
        (await HaltModule(reason)).ShouldBeOfType<InvalidEvent>();

        await _control.DidNotReceiveWithAnyArgs().HaltAsync(default, default, default!, default, default);
    }

    [Fact]
    public async Task Halting_an_already_halted_module_conflicts()
    {
        OpenHalt(HaltScope.Module, null, 1);

        (await HaltModule("again")).ShouldBeOfType<ConflictEvent>();

        await _control.DidNotReceiveWithAnyArgs().HaltAsync(default, default, default!, default, default);
    }

    // ---------------------------------------------------------------- release

    [Fact]
    public async Task Releasing_a_module_halt_by_a_different_admin_delegates_to_the_control()
    {
        RiaHalt halt = OpenHalt(HaltScope.Module, null, createdBy: 1);

        IRequestEvent result = await Release(halt.Id, TestUsers.Admin(2));

        result.ShouldBeOfType<ContentEvent<ExecutionStatusDto>>();
        await _control.Received(1).ReleaseAsync(halt.Id, 2, Arg.Any<CancellationToken>());
        RiaAuditEvent audit = await _t.NewContext().AuditEvents.SingleAsync(e => e.Type == "HaltReleased");
        (audit.SubjectType, audit.SubjectId, audit.UserId).ShouldBe((AuditTypes.Halt, halt.Id, 2));
    }

    [Fact]
    public async Task The_admin_who_halted_the_module_cannot_release_it()
    {
        RiaHalt halt = OpenHalt(HaltScope.Module, null, createdBy: 1);

        (await Release(halt.Id, TestUsers.Admin(1))).ShouldBeOfType<ForbidEvent>();

        await _control.DidNotReceiveWithAnyArgs().ReleaseAsync(default, default, default);
        (await _t.NewContext().AuditEvents.CountAsync()).ShouldBe(0);
    }

    [Theory]
    [InlineData("Trader")]
    [InlineData("Analyst")]
    public async Task Only_an_admin_can_release_a_module_halt(string role)
    {
        RiaHalt halt = OpenHalt(HaltScope.Module, null, createdBy: 1);

        (await Release(halt.Id, TestUsers.Create(5, "someone", role))).ShouldBeOfType<ForbidEvent>();

        await _control.DidNotReceiveWithAnyArgs().ReleaseAsync(default, default, default);
    }

    [Fact]
    public async Task Releasing_an_account_halt_delegates_to_the_control()
    {
        RiaAccount account = NewAccount();
        RiaHalt halt = OpenHalt(HaltScope.Account, account.Id, createdBy: 1);

        (await Release(halt.Id, TestUsers.Admin(2))).ShouldBeOfType<ContentEvent<ExecutionStatusDto>>();

        await _control.Received(1).ReleaseAsync(halt.Id, 2, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Releasing_an_unknown_or_already_released_halt_is_rejected()
    {
        RiaHalt released = OpenHalt(HaltScope.Module, null, 1);
        released.ReleasedAt = DateTime.UtcNow;
        _t.Db.SaveChanges();

        (await Release(999, TestUsers.Admin(2))).ShouldBeOfType<NotFoundEvent>();
        (await Release(released.Id, TestUsers.Admin(2))).ShouldBeOfType<ConflictEvent>();

        await _control.DidNotReceiveWithAnyArgs().ReleaseAsync(default, default, default);
    }

    // ---------------------------------------------------------------- status

    [Fact]
    public async Task Status_of_an_idle_module_is_all_zero()
    {
        IRequestEvent result = await new GetExecutionStatusQueryHandler(_t.Db).Handle(new GetExecutionStatusQuery(), default);

        ExecutionStatusDto status = result.ShouldBeOfType<ContentEvent<ExecutionStatusDto>>().GetData();
        status.ModuleHalted.ShouldBeFalse();
        status.ActiveHaltId.ShouldBeNull();
        status.HaltReason.ShouldBeNull();
        status.ActiveProposals.ShouldBe(0);
        status.OpenOrders.ShouldBe(0);
        status.HaltedAccounts.ShouldBe(0);
        status.HaltedAccountRows.ShouldBeEmpty();
        status.Worker.ShouldBeNull();
    }

    [Fact]
    public async Task Status_reports_the_module_halt_active_proposals_open_orders_and_halted_accounts()
    {
        RiaAccount a = NewAccount();
        RiaAccount b = NewAccount();
        RiaAccount c = NewAccount();
        RiaModelVersion version = Seed.Model(_t.Db, "status-model");
        RiaHalt moduleHalt = OpenHalt(HaltScope.Module, null, 1);
        OpenHalt(HaltScope.Account, a.Id, 1);
        b.IsHalted = true;
        _t.Db.SaveChanges();
        RiaHalt releasedModuleHalt = OpenHalt(HaltScope.Module, null, 1);
        releasedModuleHalt.ReleasedAt = DateTime.UtcNow;
        _t.Db.SaveChanges();

        RiaProposal approved = Seed.Proposal(_t.Db, c, version.Id, 1, status: ProposalStatus.Approved);
        Seed.Proposal(_t.Db, c, version.Id, 1, status: ProposalStatus.Executing);
        Seed.Proposal(_t.Db, c, version.Id, 1, status: ProposalStatus.PendingApproval);
        Seed.Proposal(_t.Db, c, version.Id, 1, status: ProposalStatus.Completed);
        var proposalOrder = new RiaProposalOrder { ProposalId = approved.Id, Sequence = 1, Symbol = "BTC/USDC", BaseAsset = "BTC", QuoteAsset = "USDC" };
        _t.Db.ProposalOrders.Add(proposalOrder);
        _t.Db.SaveChanges();
        foreach (RiaOrderStatus status in new[] { RiaOrderStatus.Pending, RiaOrderStatus.Working, RiaOrderStatus.PartiallyFilled, RiaOrderStatus.Filled, RiaOrderStatus.Cancelled })
        {
            _t.Db.Orders.Add(new RiaOrder { ProposalOrderId = proposalOrder.Id, ClientOrderId = $"RIA-{status}", Status = status, PlacedAt = DateTime.UtcNow });
        }

        _t.Db.SaveChanges();

        IRequestEvent result = await new GetExecutionStatusQueryHandler(_t.NewContext()).Handle(new GetExecutionStatusQuery(), default);

        ExecutionStatusDto status2 = result.ShouldBeOfType<ContentEvent<ExecutionStatusDto>>().GetData();
        status2.ModuleHalted.ShouldBeTrue();
        status2.ActiveHaltId.ShouldBe(moduleHalt.Id);
        status2.HaltReason.ShouldBe("because");
        status2.ActiveProposals.ShouldBe(2, "Approved and Executing");
        status2.OpenOrders.ShouldBe(3, "Pending, Working and PartiallyFilled");
        status2.HaltedAccounts.ShouldBe(2, "one by halt row, one by flag, counted once each");
    }

    [Fact]
    public async Task Status_lists_every_halted_account_with_its_reason_and_who_halted_it()
    {
        RiaAccount byRow = NewAccount();
        RiaAccount byFlag = NewAccount();
        RiaAccount fine = NewAccount();
        RiaHalt halt = OpenHalt(HaltScope.Account, byRow.Id, 7);
        byFlag.IsHalted = true;
        byFlag.HaltReason = "reconciliation break";
        _t.Db.SaveChanges();

        IRequestEvent result = await new GetExecutionStatusQueryHandler(_t.NewContext()).Handle(new GetExecutionStatusQuery(), default);

        ExecutionStatusDto status = result.ShouldBeOfType<ContentEvent<ExecutionStatusDto>>().GetData();
        status.HaltedAccounts.ShouldBe(2);
        status.HaltedAccountRows.Select(h => h.AccountId).ShouldBe([byRow.Id, byFlag.Id], ignoreOrder: true);
        status.HaltedAccountRows.ShouldNotContain(h => h.AccountId == fine.Id);
        HaltedAccountDto row = status.HaltedAccountRows.Single(h => h.AccountId == byRow.Id);
        row.Name.ShouldBe(byRow.Name);
        row.FirmName.ShouldNotBeNullOrEmpty();
        row.Reason.ShouldBe("because");
        row.HaltedByUserId.ShouldBe(7);
        row.HaltId.ShouldBe(halt.Id);
        row.HaltedAt.ShouldBe(halt.CreatedAt);
        HaltedAccountDto flagged = status.HaltedAccountRows.Single(h => h.AccountId == byFlag.Id);
        flagged.Reason.ShouldBe("reconciliation break");
        flagged.HaltedByUserId.ShouldBeNull();
        flagged.HaltId.ShouldBeNull();
    }

    [Fact]
    public async Task An_account_halted_by_both_flag_and_row_is_counted_once()
    {
        RiaAccount account = NewAccount();
        account.IsHalted = true;
        _t.Db.SaveChanges();
        OpenHalt(HaltScope.Account, account.Id, 1);

        IRequestEvent result = await new GetExecutionStatusQueryHandler(_t.Db).Handle(new GetExecutionStatusQuery(), default);

        result.ShouldBeOfType<ContentEvent<ExecutionStatusDto>>().GetData().HaltedAccounts.ShouldBe(1);
    }
}
