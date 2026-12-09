// Copied from Katalepsis Horizen.Ria.Tests/Features/LiveSwitchTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Integration;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

public class LiveSwitchTests : IDisposable
{
    private const int Binance = 0;

    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    private Task<IRequestEvent> SetMode(int accountId, ExecutionMode mode, IUserAccessor user) =>
        new SetAccountModeCommandHandler(_t.Db, user).Handle(new SetAccountModeCommand(accountId, mode), default);

    private Task<IRequestEvent> Approve(int accountId, IUserAccessor user) =>
        new ApproveLiveSwitchCommandHandler(_t.Db, user).Handle(new ApproveLiveSwitchCommand(accountId, "checked"), default);

    private static ModeDto Mode(IRequestEvent e) => e.ShouldBeOfType<ContentEvent<ModeDto>>().GetData();

    [Fact]
    public async Task Testnet_is_refused_without_a_linked_test_venue_wallet_and_paper_is_always_allowed()
    {
        // Adapted from Paper_and_testnet_switch_immediately_when_a_matching_wallet_is_linked: Orbit offers no venue (VenueCapabilities), so no
        // testnet wallet can be linked and the success half of that test cannot happen here. The refusals and the Paper switch remain.
        RiaAccount account = Seed.Account(_t.Db, Seed.Firm(_t.Db));

        (await SetMode(account.Id, ExecutionMode.Testnet, TestUsers.Trader(1))).ShouldBeOfType<InvalidEvent>();
        Seed.Wallet(_t.Db, account, Binance);
        (await SetMode(account.Id, ExecutionMode.Testnet, TestUsers.Trader(1))).ShouldBeOfType<InvalidEvent>();

        Mode(await SetMode(account.Id, ExecutionMode.Paper, TestUsers.Trader(1))).Mode.ShouldBe(ExecutionMode.Paper);
        (await _t.NewContext().Accounts.SingleAsync(a => a.Id == account.Id)).Mode.ShouldBe(ExecutionMode.Paper);
    }

    [Fact]
    public async Task Demo_accounts_can_never_go_live()
    {
        RiaAccount account = Seed.Account(_t.Db, Seed.Firm(_t.Db, isDemo: true));
        Seed.Wallet(_t.Db, account, Binance);

        (await SetMode(account.Id, ExecutionMode.Live, TestUsers.Admin(1))).ShouldBeOfType<ForbidEvent>();
        (await _t.NewContext().Accounts.SingleAsync(a => a.Id == account.Id)).Mode.ShouldBe(ExecutionMode.Paper);
    }

    [Fact]
    public async Task Live_needs_one_admin_approval_and_the_requester_may_give_it()
    {
        RiaAccount account = Seed.Account(_t.Db, Seed.Firm(_t.Db));
        Seed.Wallet(_t.Db, account, Binance);

        ModeDto requested = Mode(await SetMode(account.Id, ExecutionMode.Live, TestUsers.Admin(1)));
        requested.Mode.ShouldBe(ExecutionMode.Paper);
        requested.PendingApproval.ShouldNotBeNull();
        requested.PendingApproval!.Approvals.ShouldBe(0);
        requested.PendingApproval.Required.ShouldBe(1);

        (await Approve(account.Id, TestUsers.Trader(2))).ShouldBeOfType<ForbidEvent>();

        ModeDto live = Mode(await Approve(account.Id, TestUsers.Admin(1)));
        live.Mode.ShouldBe(ExecutionMode.Live);
        live.PendingApproval.ShouldBeNull();
        (await _t.NewContext().Accounts.SingleAsync(a => a.Id == account.Id)).Mode.ShouldBe(ExecutionMode.Live);
        (await Approve(account.Id, TestUsers.Admin(4))).ShouldBeOfType<ConflictEvent>();

        List<RiaApproval> approvals = await _t.NewContext().Approvals.Where(a => a.Subject == ApprovalSubject.LiveModeSwitch).ToListAsync();
        approvals.Select(a => a.UserId).ShouldBe([1]);
    }

    [Fact]
    public async Task Mode_change_cancels_open_proposals_and_is_refused_while_one_executes()
    {
        // Adapted: the Katalepsis test switches Paper to Testnet, which needs a testnet wallet Orbit cannot link. The same two rules are
        // checked on a Live account going back to Paper, and on a Paper account asking for Live while a proposal executes.
        RiaAccount account = Seed.Account(_t.Db, Seed.Firm(_t.Db), ExecutionMode.Live);
        Seed.Wallet(_t.Db, account, Binance);
        RiaModelVersion version = Seed.Model(_t.Db, "m1");
        RiaProposal pending = Seed.Proposal(_t.Db, account, version.Id, makerUserId: 5, ExecutionMode.Live);

        Mode(await SetMode(account.Id, ExecutionMode.Paper, TestUsers.Trader(1))).Mode.ShouldBe(ExecutionMode.Paper);
        (await _t.NewContext().Proposals.SingleAsync(p => p.Id == pending.Id)).Status.ShouldBe(ProposalStatus.Cancelled);

        Seed.Proposal(_t.Db, account, version.Id, makerUserId: 5, ExecutionMode.Paper, ProposalStatus.Executing);
        (await SetMode(account.Id, ExecutionMode.Live, TestUsers.Trader(1))).ShouldBeOfType<ConflictEvent>();
    }

    [Fact]
    public async Task Live_is_refused_for_firms_that_are_not_active()
    {
        RiaAccount account = Seed.Account(_t.Db, Seed.Firm(_t.Db, status: RiaFirmStatus.Onboarding));
        Seed.Wallet(_t.Db, account, Binance);

        (await SetMode(account.Id, ExecutionMode.Live, TestUsers.Trader(1))).ShouldBeOfType<InvalidEvent>();
    }

    [Fact]
    public async Task Account_summaries_flag_a_pending_live_switch_until_it_completes_or_is_cancelled()
    {
        RiaAccount requested = Seed.Account(_t.Db, Seed.Firm(_t.Db));
        Seed.Wallet(_t.Db, requested, Binance);
        RiaAccount cancelled = Seed.Account(_t.Db, Seed.Firm(_t.Db));
        Seed.Wallet(_t.Db, cancelled, Binance);
        RiaAccount untouched = Seed.Account(_t.Db, Seed.Firm(_t.Db));

        await SetMode(requested.Id, ExecutionMode.Live, TestUsers.Trader(1));
        await SetMode(cancelled.Id, ExecutionMode.Live, TestUsers.Trader(1));
        // Adapted: the Katalepsis test cancels the request by switching to Testnet (needs a testnet wallet); asking for Paper withdraws it too.
        await SetMode(cancelled.Id, ExecutionMode.Paper, TestUsers.Trader(1));

        List<AccountSummary> summaries = await _t.ReadModel().AccountSummariesAsync(null, default);
        summaries.Single(a => a.Id == requested.Id).LiveSwitchPending.ShouldBeTrue();
        summaries.Single(a => a.Id == cancelled.Id).LiveSwitchPending.ShouldBeFalse();
        summaries.Single(a => a.Id == untouched.Id).LiveSwitchPending.ShouldBeFalse();
        (await _t.ReadModel().AccountDetailAsync(requested.Id, default))!.LiveSwitchPending.ShouldBeTrue();

        await Approve(requested.Id, TestUsers.Admin(2));
        summaries = await _t.ReadModel().AccountSummariesAsync(null, default);
        summaries.Single(a => a.Id == requested.Id).LiveSwitchPending.ShouldBeFalse();
        summaries.Single(a => a.Id == requested.Id).Mode.ShouldBe(ExecutionMode.Live);
    }

    [Fact]
    public async Task Posting_the_current_mode_withdraws_a_pending_live_request()
    {
        RiaAccount account = Seed.Account(_t.Db, Seed.Firm(_t.Db));
        Seed.Wallet(_t.Db, account, Binance);
        Mode(await SetMode(account.Id, ExecutionMode.Live, TestUsers.Trader(1))).PendingApproval.ShouldNotBeNull();

        ModeDto withdrawn = Mode(await SetMode(account.Id, ExecutionMode.Paper, TestUsers.Trader(1)));

        withdrawn.Mode.ShouldBe(ExecutionMode.Paper);
        withdrawn.PendingApproval.ShouldBeNull();
        (await _t.NewContext().AuditEvents.AnyAsync(e => e.Type == AuditTypes.LiveSwitchCancelled && e.SubjectId == account.Id)).ShouldBeTrue();
        (await Approve(account.Id, TestUsers.Admin(3))).ShouldBeOfType<ConflictEvent>(); // nothing left to approve
        (await _t.NewContext().Accounts.SingleAsync(a => a.Id == account.Id)).Mode.ShouldBe(ExecutionMode.Paper);
    }
}

public class WalletLinkTests : IDisposable
{
    private readonly RiaTestDb _t = new();
    private readonly IExistingWalletReader _wallets = Substitute.For<IExistingWalletReader>();

    public WalletLinkTests()
    {
        // NSubstitute returns "" for strings by default; the real reader returns null for a free wallet.
        _wallets.GetActiveUsageAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        Register(new ExistingWalletInfo(11, "Binance main", 0, "Binance", "OffChain", false, null, "abc"));
        Register(new ExistingWalletInfo(12, "Binance testnet", 7, "BinanceTestnet", "OffChain", false, null, "def"));
        Register(new ExistingWalletInfo(13, "Deribit", 12, "Deribit", "OffChain", false, null, null));
        Register(new ExistingWalletInfo(14, "Old", 0, "Binance", "OffChain", true, null, null));
        Register(new ExistingWalletInfo(15, "Coinbase", 15, "CoinbaseExchange", "OffChain", false, null, null));
    }

    public void Dispose() => _t.Dispose();

    private void Register(ExistingWalletInfo w) => _wallets.GetAsync(w.Id, Arg.Any<CancellationToken>()).Returns(w);

    private readonly IAccountValuationService _valuation = Substitute.For<IAccountValuationService>();

    private Task<IRequestEvent> Link(int accountId, int walletId, WalletRole role) =>
        new LinkWalletCommandHandler(_t.Db, _wallets, TestUsers.Trader(1), _valuation, NullLogger<LinkWalletCommandHandler>.Instance).Handle(
            new LinkWalletCommand(accountId, walletId, role),
            default
        );

    private UnlinkWalletCommandHandler Unlinker() =>
        new(_t.Db, TestUsers.Trader(1), _valuation, NullLogger<UnlinkWalletCommandHandler>.Instance);

    [Theory]
    [InlineData(11)] // a free exchange wallet
    [InlineData(12)] // a testnet wallet
    [InlineData(13)]
    [InlineData(14)] // deleted
    [InlineData(15)]
    [InlineData(99)] // unknown
    public async Task Linking_is_refused_because_no_venue_is_offered(int walletId)
    {
        // Written for Orbit, in place of the Katalepsis tests that link wallets (Links_a_free_wallet_and_moves_a_draft_account_to_connected,
        // Linking_a_wallet_to_a_paper_account_cancels..., Refuses_wallets_used_by_the_existing_system..., A_wallet_serves_one_sma...,
        // Demo_and_testnet_accounts_only_take_test_venues...): VenueCapabilities offers no venue, so every link is refused.
        RiaAccount account = Seed.Account(_t.Db, Seed.Firm(_t.Db));

        (await Link(account.Id, walletId, WalletRole.Spot)).ShouldBeOfType<InvalidEvent>();

        (await _t.NewContext().AccountWallets.AnyAsync(w => w.AccountId == account.Id)).ShouldBeFalse();
        await _valuation.DidNotReceiveWithAnyArgs().ValueAccountAsync(default, default);
    }

    [Fact]
    public async Task Unlinking_the_last_wallet_of_a_live_account_is_refused()
    {
        RiaAccount live = Seed.Account(_t.Db, Seed.Firm(_t.Db), ExecutionMode.Live);
        RiaAccountWallet link = Seed.Wallet(_t.Db, live, 0);
        UnlinkWalletCommandHandler handler = Unlinker();

        (await handler.Handle(new UnlinkWalletCommand(live.Id, link.Id), default)).ShouldBeOfType<ConflictEvent>();

        RiaAccount paper = Seed.Account(_t.Db, Seed.Firm(_t.Db));
        RiaAccountWallet paperLink = Seed.Wallet(_t.Db, paper, 0);
        (await handler.Handle(new UnlinkWalletCommand(paper.Id, paperLink.Id), default)).ShouldBeOfType<NoContentEvent>();
        (await _t.NewContext().AccountWallets.SingleAsync(w => w.Id == paperLink.Id)).IsActive.ShouldBeFalse();
        await _valuation.Received(1).ValueAccountAsync(paper.Id, Arg.Any<CancellationToken>());
        await _valuation.DidNotReceive().ValueAccountAsync(live.Id, Arg.Any<CancellationToken>());
    }
}
