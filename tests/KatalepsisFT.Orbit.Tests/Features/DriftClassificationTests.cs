// Copied from Katalepsis Horizen.Ria.Tests/Features/DriftClassificationTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

/// <summary>Design §6: InBand below band - 0.05 pp, AtEdge within 0.05 pp of the band, OutOfBand above; band = subscribed version's Rebalance.Band.</summary>
public class DriftClassificationTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 26, 0, 0, 0, DateTimeKind.Utc);

    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    public static TheoryData<decimal, decimal, DriftStatus> Boundaries =>
        new()
        {
            // band (weight units), drift (pp), expected
            { 0.02m, 0m, DriftStatus.InBand },
            { 0.02m, 1.94m, DriftStatus.InBand },
            { 0.02m, 1.9499m, DriftStatus.InBand },
            { 0.02m, 1.95m, DriftStatus.AtEdge },
            { 0.02m, 2.00m, DriftStatus.AtEdge },
            { 0.02m, 2.05m, DriftStatus.AtEdge },
            { 0.02m, 2.0501m, DriftStatus.OutOfBand },
            { 0.02m, 7m, DriftStatus.OutOfBand },
            { 0.05m, 4.9499m, DriftStatus.InBand },
            { 0.05m, 4.95m, DriftStatus.AtEdge },
            { 0.05m, 5.05m, DriftStatus.AtEdge },
            { 0.05m, 5.0501m, DriftStatus.OutOfBand },
            { 0.005m, 0.4499m, DriftStatus.InBand },
            { 0.005m, 0.45m, DriftStatus.AtEdge },
            { 0.005m, 0.5501m, DriftStatus.OutOfBand },
        };

    private static List<AccountSummary> Summaries(IRequestEvent e) => e.ShouldBeOfType<ContentEvent<List<AccountSummary>>>().GetData();

    private static AccountDetail Detail(IRequestEvent e) => e.ShouldBeOfType<ContentEvent<AccountDetail>>().GetData();

    private Task<IRequestEvent> QuerySummaries(int firmId) =>
        new GetAccountsQueryHandler(_t.ReadModel()).Handle(new GetAccountsQuery(firmId), default);

    private Task<IRequestEvent> QueryDetail(int accountId) =>
        new GetAccountQueryHandler(_t.ReadModel()).Handle(new GetAccountQuery(accountId), default);

    /// <summary>An account following a model with the band, whose latest snapshot is BTC target 50% + drift / USDC target 50% - drift.</summary>
    private RiaAccount Follower(RiaFirm firm, decimal band, decimal driftPp, string code = "m")
    {
        RiaModelVersion version = SeedExtras.ModelWithBand(_t.Db, code + Guid.NewGuid().ToString("N")[..6], band);
        RiaAccount account = Seed.Account(_t.Db, firm);
        SeedExtras.Subscribe(_t.Db, account, version);
        decimal d = driftPp / 100m;
        SeedExtras.Snapshot(_t.Db, account, Now, 100_000m, SeedExtras.Line("BTC", 0.5m + d, 0.5m), SeedExtras.Line("USDC", 0.5m - d, 0.5m));
        return account;
    }

    [Theory]
    [MemberData(nameof(Boundaries))]
    public async Task Account_list_classifies_the_boundaries_of_the_subscribed_band(decimal band, decimal driftPp, DriftStatus expected)
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        Follower(firm, band, driftPp);

        AccountSummary summary = Summaries(await QuerySummaries(firm.Id)).ShouldHaveSingleItem();

        summary.DriftStatus.ShouldBe(expected);
        summary.MaxDriftPp.ShouldBe(driftPp);
    }

    [Theory]
    [MemberData(nameof(Boundaries))]
    public async Task Account_detail_classifies_the_same_boundaries(decimal band, decimal driftPp, DriftStatus expected)
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaAccount account = Follower(firm, band, driftPp);

        AccountDetail detail = Detail(await QueryDetail(account.Id));

        detail.DriftStatus.ShouldBe(expected);
        detail.MaxDriftPp.ShouldBe(driftPp);
        detail.Subscription.ShouldNotBeNull().Band.ShouldBe(band);
    }

    [Theory]
    [InlineData(0.0195, DriftStatus.AtEdge)]
    [InlineData(0.0205, DriftStatus.AtEdge)]
    [InlineData(0.0194, DriftStatus.InBand)]
    [InlineData(0.0206, DriftStatus.OutOfBand)]
    public async Task Negative_drift_is_classified_by_its_absolute_value(double driftWeight, DriftStatus expected)
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        decimal d = (decimal)driftWeight;
        RiaModelVersion version = SeedExtras.ModelWithBand(_t.Db, "neg", 0.02m);
        RiaAccount account = Seed.Account(_t.Db, firm);
        SeedExtras.Subscribe(_t.Db, account, version);
        SeedExtras.Snapshot(_t.Db, account, Now, 100_000m, SeedExtras.Line("BTC", 0.5m - d, 0.5m), SeedExtras.Line("USDC", 0.5m + d, 0.5m));

        AccountSummary summary = Summaries(await QuerySummaries(firm.Id)).ShouldHaveSingleItem();

        summary.MaxDriftPp.ShouldBe(d * 100m);
        summary.DriftStatus.ShouldBe(expected);
    }

    [Fact]
    public async Task The_largest_line_drift_decides_and_lines_without_a_target_are_ignored()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaModelVersion version = SeedExtras.ModelWithBand(_t.Db, "many", 0.02m);
        RiaAccount account = Seed.Account(_t.Db, firm);
        SeedExtras.Subscribe(_t.Db, account, version);
        SeedExtras.Snapshot(
            _t.Db,
            account,
            Now,
            100_000m,
            SeedExtras.Line("BTC", 0.51m, 0.50m),
            SeedExtras.Line("ETH", 0.30m, 0.30m),
            SeedExtras.Line("SOL", 0.10m, 0.12m),
            SeedExtras.Line("DOGE", 0.09m, null)
        );

        AccountSummary summary = Summaries(await QuerySummaries(firm.Id)).ShouldHaveSingleItem();

        summary.MaxDriftPp.ShouldBe(2m, "SOL is 2 pp under target; the untargeted DOGE line (9 pp) is not counted");
        summary.DriftStatus.ShouldBe(DriftStatus.AtEdge);
    }

    [Fact]
    public async Task An_account_without_a_subscription_is_NoModel_whatever_its_holdings()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaAccount account = Seed.Account(_t.Db, firm);
        SeedExtras.Snapshot(_t.Db, account, Now, 100_000m, SeedExtras.Line("BTC", 0.9m, 0.5m), SeedExtras.Line("USDC", 0.1m, 0.5m));

        AccountSummary summary = Summaries(await QuerySummaries(firm.Id)).ShouldHaveSingleItem();
        AccountDetail detail = Detail(await QueryDetail(account.Id));

        summary.DriftStatus.ShouldBe(DriftStatus.NoModel);
        summary.MaxDriftPp.ShouldBe(0m);
        summary.ModelId.ShouldBeNull();
        detail.DriftStatus.ShouldBe(DriftStatus.NoModel);
        detail.MaxDriftPp.ShouldBe(0m);
        detail.Subscription.ShouldBeNull();
    }

    [Fact]
    public async Task An_ended_subscription_means_NoModel()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaModelVersion version = SeedExtras.ModelWithBand(_t.Db, "ended", 0.02m);
        RiaAccount account = Seed.Account(_t.Db, firm);
        SeedExtras.Subscribe(_t.Db, account, version, endedAt: Now.AddDays(-1));
        SeedExtras.Snapshot(_t.Db, account, Now, 100_000m, SeedExtras.Line("BTC", 0.9m, 0.5m), SeedExtras.Line("USDC", 0.1m, 0.5m));

        Summaries(await QuerySummaries(firm.Id)).ShouldHaveSingleItem().DriftStatus.ShouldBe(DriftStatus.NoModel);
    }

    [Fact]
    public async Task Only_the_latest_snapshot_counts()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaModelVersion version = SeedExtras.ModelWithBand(_t.Db, "latest", 0.02m);
        RiaAccount account = Seed.Account(_t.Db, firm);
        SeedExtras.Subscribe(_t.Db, account, version);
        SeedExtras.Snapshot(_t.Db, account, Now.AddDays(-7), 100_000m, SeedExtras.Line("BTC", 0.7m, 0.5m), SeedExtras.Line("USDC", 0.3m, 0.5m));
        SeedExtras.Snapshot(_t.Db, account, Now, 100_000m, SeedExtras.Line("BTC", 0.505m, 0.5m), SeedExtras.Line("USDC", 0.495m, 0.5m));

        AccountSummary summary = Summaries(await QuerySummaries(firm.Id)).ShouldHaveSingleItem();

        summary.DriftStatus.ShouldBe(DriftStatus.InBand);
        summary.MaxDriftPp.ShouldBe(0.5m);
    }

    [Fact]
    public async Task The_band_comes_from_the_subscribed_version_not_from_the_models_current_one()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaModelVersion v1 = SeedExtras.ModelWithBand(_t.Db, "versions", 0.02m);
        SeedExtras.AddVersion(_t.Db, v1.ModelId, version: 2, band: 0.10m, makeCurrent: true);
        RiaAccount account = Seed.Account(_t.Db, firm);
        SeedExtras.Subscribe(_t.Db, account, v1);
        SeedExtras.Snapshot(_t.Db, account, Now, 100_000m, SeedExtras.Line("BTC", 0.53m, 0.5m), SeedExtras.Line("USDC", 0.47m, 0.5m));

        AccountSummary summary = Summaries(await QuerySummaries(firm.Id)).ShouldHaveSingleItem();

        summary.DriftStatus.ShouldBe(DriftStatus.OutOfBand, "3 pp is beyond the 2 pp band of the subscribed v1; v2's 10 pp band does not apply");
    }

    [Fact]
    public async Task Each_account_in_a_list_is_classified_against_its_own_band()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        Follower(firm, 0.02m, 0.5m, "a");
        Follower(firm, 0.02m, 2m, "b");
        Follower(firm, 0.02m, 4m, "c");
        Follower(firm, 0.05m, 4m, "d");
        Seed.Account(_t.Db, firm);

        List<AccountSummary> all = Summaries(await QuerySummaries(firm.Id));

        all.Count.ShouldBe(5);
        all.Count(a => a.DriftStatus == DriftStatus.InBand).ShouldBe(2);
        all.Count(a => a.DriftStatus == DriftStatus.AtEdge).ShouldBe(1);
        all.Count(a => a.DriftStatus == DriftStatus.OutOfBand).ShouldBe(1);
        all.Count(a => a.DriftStatus == DriftStatus.NoModel).ShouldBe(1);
    }

    [Fact]
    public async Task Detail_holdings_report_the_drift_of_each_line_in_percentage_points()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaAccount account = Follower(firm, 0.02m, 1.5m);

        AccountDetail detail = Detail(await QueryDetail(account.Id));

        detail.Holdings.Single(h => h.Asset == "BTC").DriftPp.ShouldBe(1.5m);
        detail.Holdings.Single(h => h.Asset == "USDC").DriftPp.ShouldBe(-1.5m);
    }

    [Fact]
    public async Task Nav_history_keeps_every_recent_point_and_one_per_day_further_back()
    {
        RiaFirm firm = Seed.Firm(_t.Db);
        RiaAccount account = Seed.Account(_t.Db, firm);
        DateTime latest = Now;
        for (int hoursBack = 0; hoursBack < 24 * 83; hoursBack++)
        {
            // Hourly snapshots over 83 days: far more than the old cap of 1000 newest points (about 41 days).
            _t.Db.PositionSnapshots.Add(new RiaPositionSnapshot { AccountId = account.Id, AsOf = latest.AddHours(-hoursBack), NavUsd = 100_000m + hoursBack, HoldingsJson = "[]", Source = "Test" });
        }

        _t.Db.SaveChanges();

        AccountDetail detail = Detail(await QueryDetail(account.Id));

        detail.History[0].AsOf.ShouldBeLessThanOrEqualTo(latest.AddDays(-82));
        detail.History[^1].AsOf.ShouldBe(latest);
        detail.History.Count(p => p.AsOf > latest.AddDays(-2)).ShouldBe(48, "every hourly point of the last two days");
        detail.History.Count(p => p.AsOf <= latest.AddDays(-2)).ShouldBeLessThanOrEqualTo(82, "one point per older day");
        detail.History.Zip(detail.History.Skip(1)).ShouldAllBe(pair => pair.First.AsOf < pair.Second.AsOf);
    }
}
