// Copied from Katalepsis Horizen.Ria.Tests/Features/DemoDataTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Demo;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

/// <summary>Demo database seeded once with the real catalogue; the read-only assertions below share it.</summary>
public sealed class SeededDemoFixture : IDisposable
{
    public static readonly DateTime AsOf = new(2026, 10, 26, 0, 0, 0, DateTimeKind.Utc);

    public SeededDemoFixture()
    {
        Db = new RiaTestDb();
        Result = DemoTestSupport.Seeder(Db.Db).SeedAsync(AsOf, 1, default).GetAwaiter().GetResult();
    }

    public RiaTestDb Db { get; }

    public DemoResultDto Result { get; }

    public void Dispose() => Db.Dispose();
}

internal static class DemoTestSupport
{
    public static DemoSeeder Seeder(RiaDbContext db) => new(db, new CatalogueSync(db, new ModelCatalogue()));

    /// <summary>Row count of every module table, keyed by DbSet name, for before/after comparisons.</summary>
    public static async Task<Dictionary<string, int>> CountsAsync(RiaDbContext db) =>
        new()
        {
            ["Firms"] = await db.Firms.CountAsync(),
            ["Accounts"] = await db.Accounts.CountAsync(),
            ["AccountWallets"] = await db.AccountWallets.CountAsync(),
            ["Models"] = await db.Models.CountAsync(),
            ["ModelVersions"] = await db.ModelVersions.CountAsync(),
            ["Subscriptions"] = await db.Subscriptions.CountAsync(),
            ["Approvals"] = await db.Approvals.CountAsync(),
            ["Proposals"] = await db.Proposals.CountAsync(),
            ["ProposalOrders"] = await db.ProposalOrders.CountAsync(),
            ["Orders"] = await db.Orders.CountAsync(),
            ["Fills"] = await db.Fills.CountAsync(),
            ["PaperHoldings"] = await db.PaperHoldings.CountAsync(),
            ["PositionSnapshots"] = await db.PositionSnapshots.CountAsync(),
            ["Halts"] = await db.Halts.CountAsync(),
            ["AuditEvents"] = await db.AuditEvents.CountAsync(),
        };
}

public class DemoSeedingTests : IClassFixture<SeededDemoFixture>
{
    private const decimal WeightTolerance = 0.0001m;

    private readonly SeededDemoFixture _fixture;

    public DemoSeedingTests(SeededDemoFixture fixture) => _fixture = fixture;

    [Fact]
    public void Seed_reports_three_firms_and_eighteen_accounts_on_top_of_the_catalogue()
    {
        _fixture.Result.Firms.ShouldBe(DemoData.Firms.Count);
        _fixture.Result.Accounts.ShouldBe(DemoData.Firms.Sum(f => f.Accounts.Count));
        _fixture.Result.Models.ShouldBe(new ModelCatalogue().GetModels().Count);
    }

    [Fact]
    public async Task Every_seeded_firm_and_account_is_demo()
    {
        await using RiaDbContext db = _fixture.Db.NewContext();

        (await db.Firms.AsNoTracking().ToListAsync()).ShouldAllBe(f => f.IsDemo);
        (await db.Accounts.AsNoTracking().ToListAsync()).ShouldAllBe(a => a.IsDemo);
        (await db.Firms.Select(f => f.Name).ToListAsync()).ShouldBe(DemoData.Firms.Select(f => f.Name), ignoreOrder: true);
    }

    [Fact]
    public async Task Demo_accounts_are_paper_only_with_no_venue_wallets()
    {
        await using RiaDbContext db = _fixture.Db.NewContext();

        (await db.Accounts.AsNoTracking().ToListAsync()).ShouldAllBe(a => a.Mode == ExecutionMode.Paper);
        (await db.Proposals.AsNoTracking().ToListAsync()).ShouldAllBe(p => p.Mode == ExecutionMode.Paper);
        (await db.AccountWallets.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Demo_accounts_subscribe_to_approved_catalogue_versions_and_the_rest_hold_cash()
    {
        await using RiaDbContext db = _fixture.Db.NewContext();
        int withModel = DemoData.Firms.SelectMany(f => f.Accounts).Count(a => a.ModelCode is not null);

        List<RiaSubscription> subscriptions = await db.Subscriptions.AsNoTracking().ToListAsync();

        subscriptions.Count.ShouldBe(withModel);
        List<RiaModelVersion> versions = await db.ModelVersions.AsNoTracking().Where(v => subscriptions.Select(s => s.ModelVersionId).Contains(v.Id)).ToListAsync();
        versions.ShouldAllBe(v => v.Status == ModelVersionStatus.Approved);
    }

    [Fact]
    public async Task Seeded_snapshots_are_weekly_and_deserialize_to_holding_lines()
    {
        await using RiaDbContext db = _fixture.Db.NewContext();
        List<RiaPositionSnapshot> snapshots = await db.PositionSnapshots.AsNoTracking().ToListAsync();

        snapshots.Count.ShouldBe(_fixture.Result.Accounts * DemoData.Weeks);
        foreach (IGrouping<int, RiaPositionSnapshot> perAccount in snapshots.GroupBy(s => s.AccountId))
        {
            List<DateTime> dates = perAccount.Select(s => s.AsOf).OrderBy(d => d).ToList();
            dates.Distinct().Count().ShouldBe(DemoData.Weeks);
            dates[^1].ShouldBe(SeededDemoFixture.AsOf);
            dates.Zip(dates.Skip(1), (a, b) => b - a).ShouldAllBe(gap => gap == TimeSpan.FromDays(7));
        }

        foreach (RiaPositionSnapshot snapshot in snapshots)
        {
            snapshot.Source.ShouldBe(DemoSeeder.SnapshotSource);
            snapshot.NavUsd.ShouldBeGreaterThan(0m);
            snapshot.HoldingsJson.ShouldStartWith("[");
            snapshot.HoldingsJson.ShouldContain("\"asset\"", Case.Sensitive, "holdings use the camelCase RiaJson convention");

            HoldingLine[] lines = RiaJson.Deserialize<List<HoldingLine>>(snapshot.HoldingsJson).ToArray();
            lines.ShouldNotBeEmpty();
            lines.ShouldAllBe(l => !string.IsNullOrWhiteSpace(l.Asset) && !string.IsNullOrWhiteSpace(l.Symbol));
            lines.ShouldAllBe(l => l.Instrument == "Spot" || l.Instrument == "Perp" || l.Instrument == "Option");
        }
    }

    [Fact]
    public async Task Spot_weights_of_every_snapshot_sum_to_about_one()
    {
        await using RiaDbContext db = _fixture.Db.NewContext();
        List<RiaPositionSnapshot> snapshots = await db.PositionSnapshots.AsNoTracking().ToListAsync();

        foreach (RiaPositionSnapshot snapshot in snapshots)
        {
            List<HoldingLine> spot = RiaJson.Deserialize<List<HoldingLine>>(snapshot.HoldingsJson).Where(l => l.Instrument == "Spot").ToList();
            spot.Sum(l => l.Weight).ShouldBe(1m, WeightTolerance, $"snapshot {snapshot.Id} of account {snapshot.AccountId}");
            spot.ShouldAllBe(l => l.Weight >= 0m);
            spot.Sum(l => l.ValueUsd).ShouldBe(snapshot.NavUsd, snapshot.NavUsd * 0.001m, $"spot value of snapshot {snapshot.Id} should be the NAV");
        }
    }

    [Fact]
    public async Task Subscribed_accounts_carry_target_weights_and_unsubscribed_ones_do_not()
    {
        await using RiaDbContext db = _fixture.Db.NewContext();
        HashSet<int> subscribed = (await db.Subscriptions.Select(s => s.AccountId).ToListAsync()).ToHashSet();
        List<RiaPositionSnapshot> snapshots = await db.PositionSnapshots.AsNoTracking().ToListAsync();

        foreach (RiaPositionSnapshot snapshot in snapshots)
        {
            List<HoldingLine> lines = RiaJson.Deserialize<List<HoldingLine>>(snapshot.HoldingsJson);
            if (subscribed.Contains(snapshot.AccountId))
            {
                lines.Where(l => l.Instrument == "Spot").ShouldAllBe(l => l.TargetWeight != null);
            }
            else
            {
                lines.ShouldAllBe(l => l.TargetWeight == null);
            }
        }
    }

    [Fact]
    public async Task Latest_snapshots_show_the_designed_in_band_at_edge_and_out_of_band_mix()
    {
        RiaTestDb t = _fixture.Db;
        List<AccountSummary> accounts = await t.ReadModel().AccountSummariesAsync(null, default);

        accounts.Count.ShouldBe(_fixture.Result.Accounts);
        accounts.Count(a => a.DriftStatus == DriftStatus.OutOfBand).ShouldBe(
            DemoData.Firms.SelectMany(f => f.Accounts).Count(a => a.Drift == DemoDrift.OutOfBand)
        );
        accounts.Where(a => a.ModelId is null).ShouldAllBe(a => a.DriftStatus == DriftStatus.NoModel);
        accounts.Count(a => a.DriftStatus == DriftStatus.AtEdge).ShouldBeGreaterThan(0);
        accounts.Count(a => a.DriftStatus == DriftStatus.InBand).ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task Paper_holdings_match_the_latest_snapshot_lines()
    {
        await using RiaDbContext db = _fixture.Db.NewContext();
        Dictionary<int, RiaPositionSnapshot> latest = await _fixture.Db.ReadModel().LatestSnapshotsAsync(await db.Accounts.Select(a => a.Id).ToListAsync(), default);
        List<RiaPaperHolding> holdings = await db.PaperHoldings.AsNoTracking().ToListAsync();

        foreach ((int accountId, RiaPositionSnapshot snapshot) in latest)
        {
            int lines = RiaJson.Deserialize<List<HoldingLine>>(snapshot.HoldingsJson).Count;
            holdings.Count(h => h.AccountId == accountId).ShouldBe(lines);
        }
    }

    [Fact]
    public async Task One_pending_paper_proposal_per_firm_and_completed_ones_are_approved_by_the_demo_checker()
    {
        await using RiaDbContext db = _fixture.Db.NewContext();
        List<RiaProposal> proposals = await db.Proposals.AsNoTracking().Include(p => p.Account).ToListAsync();

        proposals.Where(p => p.Status == ProposalStatus.PendingApproval).Select(p => p.Account!.FirmId).Distinct().Count().ShouldBe(DemoData.Firms.Count);
        proposals.ShouldAllBe(p => p.CreatedByUserId == DemoData.DemoMakerUserId);
        List<RiaApproval> approvals = await db.Approvals.AsNoTracking().ToListAsync();
        approvals.ShouldAllBe(a => a.UserId == DemoData.DemoCheckerUserId && a.Decision == ApprovalDecision.Approved);
        approvals.Count.ShouldBe(proposals.Count(p => p.Status == ProposalStatus.Completed));
    }

    [Fact]
    public async Task Every_order_the_demo_places_carries_a_RIA_client_order_id()
    {
        await using RiaDbContext db = _fixture.Db.NewContext();

        List<string> ids = await db.Orders.AsNoTracking().Select(o => o.ClientOrderId).ToListAsync();

        ids.ShouldNotBeEmpty();
        ids.ShouldAllBe(id => id.StartsWith("RIA-", StringComparison.Ordinal));
        ids.Distinct().Count().ShouldBe(ids.Count);
    }
}

public class DemoSeedIdempotencyTests : IDisposable
{
    private static readonly DateTime AsOf = SeededDemoFixture.AsOf;

    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task Seeding_twice_returns_the_same_counts_and_adds_no_rows()
    {
        DemoSeeder seeder = DemoTestSupport.Seeder(_t.Db);

        DemoResultDto first = await seeder.SeedAsync(AsOf, 1, default);
        Dictionary<string, int> afterFirst = await DemoTestSupport.CountsAsync(_t.NewContext());
        DemoResultDto second = await seeder.SeedAsync(AsOf, 1, default);
        Dictionary<string, int> afterSecond = await DemoTestSupport.CountsAsync(_t.NewContext());

        second.ShouldBe(first);
        afterSecond.ShouldBe(afterFirst);
    }

    [Fact]
    public async Task Seeding_with_a_fresh_seeder_and_a_later_date_still_adds_nothing()
    {
        DemoResultDto first = await DemoTestSupport.Seeder(_t.Db).SeedAsync(AsOf, 1, default);
        Dictionary<string, int> afterFirst = await DemoTestSupport.CountsAsync(_t.NewContext());

        using RiaDbContext other = _t.NewContext();
        DemoResultDto second = await DemoTestSupport.Seeder(other).SeedAsync(AsOf.AddDays(30), 2, default);

        second.ShouldBe(first);
        (await DemoTestSupport.CountsAsync(_t.NewContext())).ShouldBe(afterFirst);
    }

    [Fact]
    public async Task Seeding_writes_a_DemoSeeded_audit_event_only_the_first_time()
    {
        DemoSeeder seeder = DemoTestSupport.Seeder(_t.Db);

        await seeder.SeedAsync(AsOf, 1, default);
        await seeder.SeedAsync(AsOf, 1, default);

        (await _t.NewContext().AuditEvents.CountAsync(e => e.Type == "DemoSeeded" && e.SubjectType == AuditTypes.Demo)).ShouldBe(1);
    }

    [Fact]
    public async Task Seeding_skips_a_demo_firm_that_already_exists_by_name()
    {
        string existing = DemoData.Firms[1].Name;
        _t.Db.Firms.Add(new RiaFirm { Name = existing, IsDemo = true, CreatedAt = DateTime.UtcNow });
        _t.Db.SaveChanges();

        DemoResultDto result = await DemoTestSupport.Seeder(_t.Db).SeedAsync(AsOf, 1, default);

        result.Firms.ShouldBe(DemoData.Firms.Count);
        result.Accounts.ShouldBe(DemoData.Firms.Where(f => f.Name != existing).Sum(f => f.Accounts.Count));
        (await _t.NewContext().Firms.CountAsync(f => f.Name == existing)).ShouldBe(1);
    }

    [Fact]
    public async Task Seeding_does_not_touch_existing_non_demo_firms()
    {
        RiaFirm real = Seed.Firm(_t.Db);
        RiaAccount realAccount = Seed.Account(_t.Db, real);

        await DemoTestSupport.Seeder(_t.Db).SeedAsync(AsOf, 1, default);

        await using RiaDbContext db = _t.NewContext();
        (await db.Firms.CountAsync(f => !f.IsDemo)).ShouldBe(1);
        (await db.Accounts.SingleAsync(a => a.Id == realAccount.Id)).IsDemo.ShouldBeFalse();
    }
}

public class DemoDeleteTests : IDisposable
{
    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    /// <summary>A real firm with an account, wallet link, subscription, snapshot, paper holding, proposal, approvals, halt and audit rows.</summary>
    private (RiaFirm Firm, RiaAccount Account, RiaProposal Proposal) SeedRealTenant()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaAccount account = Seed.Account(_t.Db, firm);
        Seed.Wallet(_t.Db, account, marketCode: 0);
        RiaModelVersion version = Seed.Model(_t.Db, "real-custom-model");
        RiaModel model = _t.Db.Models.Single(m => m.Code == "real-custom-model");
        _t.Db.Subscriptions.Add(new RiaSubscription { AccountId = account.Id, ModelId = model.Id, ModelVersionId = version.Id, StartedAt = DateTime.UtcNow });
        _t.Db.PositionSnapshots.Add(
            new RiaPositionSnapshot
            {
                AccountId = account.Id,
                AsOf = DateTime.UtcNow.Date,
                NavUsd = 1000m,
                HoldingsJson = RiaJson.Serialize(new List<HoldingLine>()),
                Source = "Test",
            }
        );
        _t.Db.PaperHoldings.Add(new RiaPaperHolding { AccountId = account.Id, Instrument = InstrumentType.Spot, Symbol = "BTC", Quantity = 1m, UpdatedAt = DateTime.UtcNow });
        RiaProposal proposal = Seed.Proposal(_t.Db, account, version.Id, makerUserId: 5);
        _t.Db.Approvals.Add(
            new RiaApproval { Subject = ApprovalSubject.Proposal, SubjectId = proposal.Id, UserId = 6, UserName = "checker", Decision = ApprovalDecision.Approved, CreatedAt = DateTime.UtcNow }
        );
        _t.Db.Approvals.Add(
            new RiaApproval { Subject = ApprovalSubject.LiveModeSwitch, SubjectId = account.Id, UserId = 6, UserName = "checker", Decision = ApprovalDecision.Approved, CreatedAt = DateTime.UtcNow }
        );
        _t.Db.Halts.Add(new RiaHalt { Scope = HaltScope.Account, AccountId = account.Id, Reason = "test", CreatedAt = DateTime.UtcNow, CreatedByUserId = 5 });
        RiaAudit.Add(_t.Db, "FirmCreated", AuditTypes.Firm, firm.Id, 5);
        RiaAudit.Add(_t.Db, "AccountCreated", AuditTypes.Account, account.Id, 5);
        RiaAudit.Add(_t.Db, "ProposalCreated", AuditTypes.Proposal, proposal.Id, 5);
        RiaAudit.Add(_t.Db, "ModelCreated", AuditTypes.Model, model.Id, 5);
        _t.Db.SaveChanges();
        return (firm, account, proposal);
    }

    [Fact]
    public async Task Delete_removes_every_demo_firm_account_and_dependent_row()
    {
        await DemoTestSupport.Seeder(_t.Db).SeedAsync(SeededDemoFixture.AsOf, 1, default);

        DemoResultDto result = await DemoTestSupport.Seeder(_t.Db).DeleteAsync(1, default);

        result.Firms.ShouldBe(DemoData.Firms.Count);
        result.Accounts.ShouldBe(DemoData.Firms.Sum(f => f.Accounts.Count));
        Dictionary<string, int> counts = await DemoTestSupport.CountsAsync(_t.NewContext());
        foreach (string table in new[] { "Firms", "Accounts", "Subscriptions", "Approvals", "Proposals", "ProposalOrders", "Orders", "Fills", "PaperHoldings", "PositionSnapshots", "AccountWallets", "Halts" })
        {
            counts[table].ShouldBe(0, table);
        }
    }

    [Fact]
    public async Task Delete_keeps_the_catalogue_models_and_only_leaves_the_audit_trail_of_the_operation()
    {
        await DemoTestSupport.Seeder(_t.Db).SeedAsync(SeededDemoFixture.AsOf, 1, default);
        int models = await _t.NewContext().Models.CountAsync();
        int versions = await _t.NewContext().ModelVersions.CountAsync();

        await DemoTestSupport.Seeder(_t.Db).DeleteAsync(9, default);

        await using RiaDbContext db = _t.NewContext();
        (await db.Models.CountAsync()).ShouldBe(models);
        (await db.ModelVersions.CountAsync()).ShouldBe(versions);
        List<RiaAuditEvent> audit = await db.AuditEvents.ToListAsync();
        audit.Where(e => e.SubjectType is AuditTypes.Firm or AuditTypes.Account or AuditTypes.Proposal).ShouldBeEmpty();
        audit.ShouldContain(e => e.Type == "DemoDeleted" && e.UserId == 9);
        audit.ShouldContain(e => e.Type == "DemoSeeded");
        audit.ShouldContain(e => e.Type == "CatalogueSynced");
    }

    [Fact]
    public async Task Delete_leaves_real_firms_accounts_models_and_audit_rows_intact()
    {
        (RiaFirm firm, RiaAccount account, RiaProposal proposal) = SeedRealTenant();
        await DemoTestSupport.Seeder(_t.Db).SeedAsync(SeededDemoFixture.AsOf, 1, default);
        Dictionary<string, int> realRows = await RealRowCountsAsync(firm.Id, account.Id, proposal.Id);
        realRows.Values.ShouldAllBe(c => c > 0, "the fixture must have rows in every table that the delete touches");

        await DemoTestSupport.Seeder(_t.Db).DeleteAsync(1, default);

        (await RealRowCountsAsync(firm.Id, account.Id, proposal.Id)).ShouldBe(realRows);
        await using RiaDbContext db = _t.NewContext();
        (await db.Firms.SingleAsync()).Id.ShouldBe(firm.Id);
        (await db.Accounts.SingleAsync()).Id.ShouldBe(account.Id);
        (await db.Models.AnyAsync(m => m.Code == "real-custom-model")).ShouldBeTrue();
        (await db.Models.CountAsync()).ShouldBe(new ModelCatalogue().GetModels().Count + 1);
        (await db.AuditEvents.CountAsync(e => e.Type == "ModelCreated")).ShouldBe(1);
        (await db.AuditEvents.CountAsync(e => e.Type == "FirmCreated")).ShouldBe(1);
    }

    [Fact]
    public async Task Delete_is_safe_when_nothing_was_seeded_and_never_touches_real_data()
    {
        (RiaFirm firm, RiaAccount account, RiaProposal proposal) = SeedRealTenant();
        Dictionary<string, int> realRows = await RealRowCountsAsync(firm.Id, account.Id, proposal.Id);

        DemoResultDto result = await DemoTestSupport.Seeder(_t.Db).DeleteAsync(1, default);

        result.ShouldBe(new DemoResultDto(0, 0, 0));
        (await RealRowCountsAsync(firm.Id, account.Id, proposal.Id)).ShouldBe(realRows);
    }

    [Fact]
    public async Task Delete_removes_a_demo_account_of_a_real_firm_but_keeps_the_firm_and_its_real_accounts()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaAccount real = Seed.Account(_t.Db, firm);
        RiaAccount demo = Seed.Account(_t.Db, firm, isDemo: true);

        DemoResultDto result = await DemoTestSupport.Seeder(_t.Db).DeleteAsync(1, default);

        result.ShouldBe(new DemoResultDto(0, 1, 0));
        await using RiaDbContext db = _t.NewContext();
        (await db.Firms.CountAsync(f => f.Id == firm.Id)).ShouldBe(1);
        (await db.Accounts.Select(a => a.Id).ToListAsync()).ShouldBe([real.Id]);
        demo.Id.ShouldNotBe(real.Id);
    }

    [Fact]
    public async Task Delete_removes_a_real_account_that_sits_inside_a_demo_firm()
    {
        RiaFirm demoFirm = Seed.Firm(_t.Db, isDemo: true);
        Seed.Account(_t.Db, demoFirm, isDemo: false);

        DemoResultDto result = await DemoTestSupport.Seeder(_t.Db).DeleteAsync(1, default);

        result.ShouldBe(new DemoResultDto(1, 1, 0));
        (await DemoTestSupport.CountsAsync(_t.NewContext()))["Accounts"].ShouldBe(0);
    }

    [Fact]
    public async Task Seed_delete_seed_round_trips_to_the_same_counts()
    {
        DemoSeeder seeder = DemoTestSupport.Seeder(_t.Db);
        DemoResultDto first = await seeder.SeedAsync(SeededDemoFixture.AsOf, 1, default);
        Dictionary<string, int> afterSeed = await DemoTestSupport.CountsAsync(_t.NewContext());
        await seeder.DeleteAsync(1, default);

        DemoResultDto again = await seeder.SeedAsync(SeededDemoFixture.AsOf, 1, default);

        again.ShouldBe(first);
        Dictionary<string, int> afterReseed = await DemoTestSupport.CountsAsync(_t.NewContext());
        foreach (string table in afterSeed.Keys.Where(k => k is not ("AuditEvents")))
        {
            afterReseed[table].ShouldBe(afterSeed[table], table);
        }
    }

    private async Task<Dictionary<string, int>> RealRowCountsAsync(int firmId, int accountId, int proposalId)
    {
        await using RiaDbContext db = _t.NewContext();
        return new Dictionary<string, int>
        {
            ["Firm"] = await db.Firms.CountAsync(f => f.Id == firmId),
            ["Account"] = await db.Accounts.CountAsync(a => a.Id == accountId),
            ["Wallets"] = await db.AccountWallets.CountAsync(w => w.AccountId == accountId),
            ["Subscriptions"] = await db.Subscriptions.CountAsync(s => s.AccountId == accountId),
            ["Snapshots"] = await db.PositionSnapshots.CountAsync(s => s.AccountId == accountId),
            ["PaperHoldings"] = await db.PaperHoldings.CountAsync(h => h.AccountId == accountId),
            ["Proposal"] = await db.Proposals.CountAsync(p => p.Id == proposalId),
            ["ProposalApproval"] = await db.Approvals.CountAsync(a => a.Subject == ApprovalSubject.Proposal && a.SubjectId == proposalId),
            ["LiveApproval"] = await db.Approvals.CountAsync(a => a.Subject == ApprovalSubject.LiveModeSwitch && a.SubjectId == accountId),
            ["Halts"] = await db.Halts.CountAsync(h => h.AccountId == accountId),
            ["FirmAudit"] = await db.AuditEvents.CountAsync(e => e.SubjectType == AuditTypes.Firm && e.SubjectId == firmId),
            ["AccountAudit"] = await db.AuditEvents.CountAsync(e => e.SubjectType == AuditTypes.Account && e.SubjectId == accountId),
            ["ProposalAudit"] = await db.AuditEvents.CountAsync(e => e.SubjectType == AuditTypes.Proposal && e.SubjectId == proposalId),
        };
    }

    [Fact]
    public async Task Demo_deletion_is_refused_while_a_demo_account_has_a_proposal_in_flight()
    {
        RiaFirm firm = Seed.Firm(_t.Db, isDemo: true);
        RiaAccount account = Seed.Account(_t.Db, firm, ExecutionMode.Testnet);
        RiaModelVersion version = Seed.Model(_t.Db, "demo-inflight");
        RiaProposal proposal = Seed.Proposal(_t.Db, account, version.Id, makerUserId: 5, ExecutionMode.Testnet, ProposalStatus.Executing);

        DemoDeletionBlockedException error = await Should.ThrowAsync<DemoDeletionBlockedException>(() => DemoTestSupport.Seeder(_t.Db).DeleteAsync(1, default));

        error.Message.ShouldContain("approved or executing");
        (await _t.NewContext().Proposals.AnyAsync(p => p.Id == proposal.Id)).ShouldBeTrue();
        (await _t.NewContext().Firms.AnyAsync(f => f.Id == firm.Id)).ShouldBeTrue();
    }
}

public class DemoReseedAfterRenameTests : IDisposable
{
    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task A_renamed_demo_firm_is_recognised_and_not_seeded_again()
    {
        await DemoTestSupport.Seeder(_t.Db).SeedAsync(SeededDemoFixture.AsOf, 1, default);
        RiaFirm firm = _t.Db.Firms.First(f => f.IsDemo);
        firm.Name = "Renamed by an admin";
        _t.Db.SaveChanges();
        Dictionary<string, int> before = await DemoTestSupport.CountsAsync(_t.NewContext());

        using RiaDbContext other = _t.NewContext();
        DemoResultDto result = await DemoTestSupport.Seeder(other).SeedAsync(SeededDemoFixture.AsOf, 1, default);

        result.Firms.ShouldBe(before["Firms"]);
        (await DemoTestSupport.CountsAsync(_t.NewContext())).ShouldBe(before);
    }
}
