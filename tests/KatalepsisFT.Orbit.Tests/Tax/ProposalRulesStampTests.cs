// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Proposals;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tax;
using KatalepsisFT.Orbit.Tests.Execution;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

/// <summary>A proposal records the rules it was built under; approval refuses one whose account's rules changed since.</summary>
public class ProposalRulesStampTests : IDisposable
{
    private static readonly DateTime Changed = new(2026, 11, 3, 10, 30, 15, 250, DateTimeKind.Utc);

    private readonly ExecutionFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private int SeedAccount(DateTime? changedAt) =>
        _fixture.SeedAccount(
            ExecutionFixture.Balanced(),
            restrictions: new RiaAccountRestrictions { ChangedAt = changedAt },
            cashAsset: "USDT",
            spot: new Dictionary<string, decimal> { ["BTC"] = 1m, ["USDT"] = 25_000m }
        );

    private async Task<int> RebalanceAsync(int accountId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        ProposalGenerationResult result = await _fixture.ProposalService(db).GenerateAsync(accountId, ProposalKind.Rebalance, 1, default);
        result.Success.ShouldBeTrue(result.Error);
        return result.ProposalId!.Value;
    }

    private async Task<int> HarvestAsync(int accountId)
    {
        using (RiaDbContext seed = _fixture.NewDb())
        {
            seed.TaxLots.Add(new RiaTaxLot { AccountId = accountId, Asset = "BTC", AcquiredAt = DateTime.UtcNow.AddDays(-30), Quantity = 1m, RemainingQuantity = 1m, CostPerUnitUsd = 60_000m });
            seed.SaveChanges();
        }

        await using RiaDbContext db = _fixture.NewDb();
        var harvest = new HarvestService(db, new AccountData(db), _fixture.Evaluator(db, null), new TaxService(db, TimeProvider.System), Options.Create(_fixture.Options), TimeProvider.System, NullLogger<HarvestService>.Instance);
        ProposalGenerationResult result = await harvest.GenerateAsync(accountId, null, 1, default);
        result.Success.ShouldBeTrue(result.Error);
        return result.ProposalId!.Value;
    }

    private async Task<DateTime?> StampAsync(int proposalId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        return RiaJson.Deserialize<ProposalTargets>((await db.Proposals.SingleAsync(p => p.Id == proposalId)).TargetsJson).RulesChangedAt;
    }

    private async Task<IRequestEvent> ApproveAsync(int proposalId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        return await new ApproveProposalCommandHandler(db, new RiaReadModel(db, []), TestUsers.Admin(2)).Handle(new ApproveProposalCommand(proposalId, "ok"), default);
    }

    private void SetRules(int accountId, DateTime? changedAt)
    {
        using RiaDbContext db = _fixture.NewDb();
        db.Accounts.Single(a => a.Id == accountId).RestrictionsJson = RiaJson.Serialize(new RiaAccountRestrictions { ChangedAt = changedAt });
        db.SaveChanges();
    }

    private async Task<ProposalStatus> StatusAsync(int proposalId)
    {
        await using RiaDbContext db = _fixture.NewDb();
        return (await db.Proposals.SingleAsync(p => p.Id == proposalId)).Status;
    }

    [Fact]
    public async Task Generated_proposals_carry_the_accounts_change_stamp_or_none_when_the_rules_never_changed()
    {
        int never = SeedAccount(null);
        int changed = SeedAccount(Changed);

        (await StampAsync(await RebalanceAsync(never))).ShouldBeNull();
        (await StampAsync(await RebalanceAsync(changed))).ShouldBe(Changed);
        // (a harvest cannot be generated while a rebalance of the account is open, so each uses a fresh account)
        (await StampAsync(await HarvestAsync(SeedAccount(null)))).ShouldBeNull();
        (await StampAsync(await HarvestAsync(SeedAccount(Changed)))).ShouldBe(Changed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approval_succeeds_when_the_stamps_match_both_none_or_both_the_same_timestamp(bool withStamp)
    {
        int accountId = SeedAccount(withStamp ? Changed : null);
        int proposalId = await RebalanceAsync(accountId);

        IRequestEvent result = await ApproveAsync(proposalId);

        result.ShouldBeOfType<ContentEvent<ProposalDetail>>();
        (await StatusAsync(proposalId)).ShouldBe(ProposalStatus.Approved);
    }

    [Fact]
    public async Task A_harvest_is_approvable_when_the_stamps_match_and_refused_when_they_do_not()
    {
        int ok = await HarvestAsync(SeedAccount(Changed));
        int stale = await HarvestAsync(SeedAccount(Changed));
        using (RiaDbContext db = _fixture.NewDb())
        {
            SetRules(db.Proposals.Single(p => p.Id == stale).AccountId, Changed.AddHours(1));
        }

        (await ApproveAsync(ok)).ShouldBeOfType<ContentEvent<ProposalDetail>>();
        (await ApproveAsync(stale)).ShouldBeOfType<ConflictEvent>();
    }

    [Theory]
    [InlineData(false)] // never stamped, then stamped
    [InlineData(true)] // stamped, then stamped later
    public async Task Approval_is_refused_when_the_rules_changed_after_the_proposal_was_built_and_it_was_not_cancelled(bool built_with_stamp)
    {
        int accountId = SeedAccount(built_with_stamp ? Changed : null);
        int proposalId = await RebalanceAsync(accountId);
        SetRules(accountId, Changed.AddMinutes(5)); // written behind the proposal's back: it is still PendingApproval

        IRequestEvent result = await ApproveAsync(proposalId);

        result.ShouldBeOfType<ConflictEvent>().GetReason().ShouldBe("The client's rules changed after this proposal was generated; generate a new one.");
        (await StatusAsync(proposalId)).ShouldBe(ProposalStatus.PendingApproval);
    }

    [Fact]
    public async Task A_proposal_without_a_stamp_such_as_a_seeded_demo_one_is_approvable_while_the_rules_never_changed()
    {
        int accountId = SeedAccount(null);
        int proposalId;
        await using (RiaDbContext db = _fixture.NewDb())
        {
            var proposal = new RiaProposal
            {
                AccountId = accountId,
                ModelVersionId = (await db.Subscriptions.SingleAsync(s => s.AccountId == accountId)).ModelVersionId,
                Kind = ProposalKind.Rebalance,
                Status = ProposalStatus.PendingApproval,
                Mode = ExecutionMode.Paper,
                RequiredApprovals = 1,
                TargetsJson = "{}",
                CreatedAt = DateTime.UtcNow,
                CreatedByUserId = 1,
            };
            db.Proposals.Add(proposal);
            await db.SaveChangesAsync();
            proposalId = proposal.Id;
        }

        (await ApproveAsync(proposalId)).ShouldBeOfType<ContentEvent<ProposalDetail>>();
        (await StatusAsync(proposalId)).ShouldBe(ProposalStatus.Approved);
    }
}
