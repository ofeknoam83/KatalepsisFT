// Copied from Katalepsis Horizen.Ria.Tests/Features/SubscriptionTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

/// <summary>Changing the model of an account: open proposals of the old model, and the drift snapshot.</summary>
public class SubscriptionTests : IDisposable
{
    private readonly RiaTestDb _t = new();
    private readonly IAccountValuationService _valuation = Substitute.For<IAccountValuationService>();

    public void Dispose() => _t.Dispose();

    private Task<IRequestEvent> Subscribe(int accountId, int modelId) =>
        new SubscribeAccountCommandHandler(_t.Db, _t.ReadModel(), TestUsers.Trader(7), _valuation, NullLogger<SubscribeAccountCommandHandler>.Instance)
            .Handle(new SubscribeAccountCommand(accountId, modelId), default);

    private (RiaAccount Account, RiaModelVersion Old, RiaModel New) Setup()
    {
        RiaFirm firm = Seed.Firm(_t.Db, policy: new RiaPolicy { ApprovedModelCodes = ["old-model", "new-model"], MaxWeightPerAsset = 1m });
        RiaAccount account = Seed.Account(_t.Db, firm);
        RiaModelVersion old = Seed.Model(_t.Db, "old-model");
        SeedExtras.Subscribe(_t.Db, account, old);
        Seed.Model(_t.Db, "new-model");
        return (account, old, _t.Db.Models.Single(m => m.Code == "new-model"));
    }

    [Fact]
    public async Task Switching_model_cancels_pending_proposals_of_the_old_model_and_revalues_the_account()
    {
        (RiaAccount account, RiaModelVersion old, RiaModel next) = Setup();
        RiaProposal pending = Seed.Proposal(_t.Db, account, old.Id, makerUserId: 5);

        IRequestEvent result = await Subscribe(account.Id, next.Id);

        result.ShouldBeOfType<ContentEvent<AccountDetail>>().GetData().ModelCode.ShouldBe("new-model");
        await using var db = _t.NewContext();
        RiaProposal cancelled = await db.Proposals.SingleAsync(p => p.Id == pending.Id);
        cancelled.Status.ShouldBe(ProposalStatus.Cancelled);
        cancelled.Error!.ShouldContain("new-model");
        (await db.AuditEvents.AnyAsync(e => e.Type == "ProposalCancelled" && e.SubjectId == pending.Id)).ShouldBeTrue();
        await _valuation.Received(1).ValueAccountAsync(account.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Switching_model_is_refused_while_a_proposal_is_approved_or_executing()
    {
        (RiaAccount account, RiaModelVersion old, RiaModel next) = Setup();
        Seed.Proposal(_t.Db, account, old.Id, makerUserId: 5, status: ProposalStatus.Approved);

        (await Subscribe(account.Id, next.Id)).ShouldBeOfType<ConflictEvent>();

        (await _t.NewContext().Subscriptions.SingleAsync(s => s.AccountId == account.Id && s.EndedAt == null)).ModelVersionId.ShouldBe(old.Id);
        await _valuation.DidNotReceiveWithAnyArgs().ValueAccountAsync(default, default);
    }
}
