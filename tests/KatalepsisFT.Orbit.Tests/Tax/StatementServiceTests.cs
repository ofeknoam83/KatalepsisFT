// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Integration.MarketData;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Statements;
using KatalepsisFT.Orbit.Tax;
using KatalepsisFT.Orbit.Tests.Engine.MarketData;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

public class StatementServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly TaxDb _t = new();

    public void Dispose() => _t.Dispose();

    private StatementService Service()
    {
        var time = new FixedTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero));
        RiaDbContext db = _t.NewContext();
        var binance = new BinancePublicClient(new FakeHttpMessageHandler().Factory(), new MemoryCache(new MemoryCacheOptions()), time); // no prices: no benchmark
        return new StatementService(db, new TaxService(db, time), binance, time);
    }

    private RiaAccount Account(decimal feeBps = 0m, RiaFirm? firm = null)
    {
        RiaFirm f = firm ?? Seed.Firm(_t.Db);
        f.PlatformFeeBps = feeBps;
        _t.Db.SaveChanges();
        return Seed.Account(_t.Db, f);
    }

    private void Value(RiaAccount account, DateTime asOf, decimal nav, params HoldingLine[] lines) => SeedExtras.Snapshot(_t.Db, account, asOf, nav, lines);

    private static HoldingLine Line(string asset, decimal value) =>
        new() { Asset = asset, Instrument = "Spot", Symbol = asset, Quantity = 1m, PriceUsd = value, ValueUsd = value, Weight = 1m, TargetWeight = 1m };

    // ------------------------------------------------------------ the statement

    [Fact]
    public async Task There_is_no_statement_for_an_unknown_account_or_one_that_was_never_valued()
    {
        RiaAccount never = Account();

        (await Service().ClientStatementAsync(9999, default)).ShouldBeNull();
        (await Service().ClientStatementAsync(never.Id, default)).ShouldBeNull();
    }

    [Fact]
    public async Task Every_value_a_user_can_enter_is_html_encoded()
    {
        const string Script = "<script>alert(1)</script>\"x";
        RiaFirm firm = Seed.Firm(_t.Db);
        firm.Name = "<b>\"Firm\"</b>";
        RiaAccount account = Account(25m, firm);
        account.Name = Script;
        account.Custodian = "Cust<img src=x onerror=1>";
        account.RestrictionsJson = RiaJson.Serialize(new RiaAccountRestrictions { ExcludedAssets = ["<s>X</s>"], MaxWeights = new() { ["<em>Y</em>"] = 0.1m } });
        RiaModelVersion version = Seed.Model(_t.Db, "stmt-model");
        _t.Db.Models.Single(m => m.Id == version.ModelId).Name = "<i>Model</i>";
        _t.Db.SaveChanges();
        SeedExtras.Subscribe(_t.Db, account, version);
        Value(account, Now.AddDays(-1), 1_000m, Line("<u>A</u>", 1_000m));

        string html = (await Service().ClientStatementAsync(account.Id, default)).ShouldNotBeNull();

        html.ShouldNotContain("<script>alert");
        html.ShouldNotContain("<img src=x");
        html.ShouldNotContain("<b>\"Firm\"");
        html.ShouldNotContain("<i>Model</i>");
        html.ShouldNotContain("<s>X</s>");
        html.ShouldNotContain("<em>Y</em>");
        html.ShouldNotContain("<u>A</u>");
        html.ShouldContain("&lt;script&gt;alert(1)&lt;/script&gt;&quot;x");
        html.ShouldContain("&lt;b&gt;&quot;Firm&quot;&lt;/b&gt;");
        html.ShouldContain("Cust&lt;img src=x onerror=1&gt;");
        html.ShouldContain("&lt;i&gt;Model&lt;/i&gt;");
        html.ShouldContain("&lt;s&gt;X&lt;/s&gt;");
        html.ShouldContain("&lt;em&gt;Y&lt;/em&gt; at most 10%");
        html.ShouldContain("&lt;u&gt;A&lt;/u&gt;");
        html.ShouldContain("25 basis points");
    }

    [Fact]
    public async Task One_point_a_day_is_used_when_several_snapshots_share_a_day()
    {
        RiaAccount account = Account();
        Value(account, Now.AddDays(-10).Date.AddHours(9), 50_000m, Line("BTC", 50_000m));
        Value(account, Now.AddDays(-3).Date.AddHours(8), 60_000m, Line("BTC", 60_000m));
        Value(account, Now.AddDays(-3).Date.AddHours(14), 70_000m, Line("BTC", 70_000m));
        Value(account, Now.AddDays(-3).Date.AddHours(20), 80_000m, Line("BTC", 80_000m));

        string html = (await Service().ClientStatementAsync(account.Id, default)).ShouldNotBeNull();

        html.ShouldContain("$80,000"); // the last snapshot of the day is the value
        html.ShouldContain("Started at $50,000");
        html.ShouldContain("+60.0%"); // 50,000 to 80,000, not to 60,000 or 70,000
        html.ShouldNotContain("+20.0%");
        html.ShouldNotContain("+40.0%");
    }

    [Fact]
    public async Task An_ira_shows_the_not_taxable_sentence_and_no_harvest_line()
    {
        RiaAccount ira = Account();
        ira.AccountType = RiaAccountType.Ira;
        _t.Db.SaveChanges();
        Value(ira, Now.AddDays(-1), 1_000m, Line("BTC", 1_000m));
        RiaAccount taxable = Account();
        Value(taxable, Now.AddDays(-1), 1_000m, Line("BTC", 1_000m));

        string iraHtml = (await Service().ClientStatementAsync(ira.Id, default)).ShouldNotBeNull();
        string taxableHtml = (await Service().ClientStatementAsync(taxable.Id, default)).ShouldNotBeNull();

        iraHtml.ShouldContain(TaxService.NotTaxableReason(ira)!);
        iraHtml.ShouldNotContain("Losses that could still be harvested");
        taxableHtml.ShouldContain("Losses that could still be harvested");
        taxableHtml.ShouldNotContain(TaxService.NotTaxableReason(ira)!);
    }

    [Fact]
    public async Task An_example_account_is_marked_and_an_account_without_a_model_says_so()
    {
        RiaAccount account = Account();
        account.IsDemo = true;
        _t.Db.SaveChanges();
        Value(account, Now.AddDays(-1), 1_000m, Line("BTC", 1_000m));

        string html = (await Service().ClientStatementAsync(account.Id, default)).ShouldNotBeNull();

        html.ShouldContain("Example account");
        html.ShouldContain("No model yet");
        html.ShouldContain("<!doctype html>");
    }

    // ------------------------------------------------------------ fees

    [Fact]
    public async Task Fees_accrue_bps_times_value_times_days_over_365_from_the_quarter_start_and_the_year_is_bps_times_current_value()
    {
        RiaAccount account = Account(feeBps: 50m);
        Value(account, new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc), 1_000_000m, Line("BTC", 1m)); // long before the quarter: not counted
        Value(account, new DateTime(2026, 9, 28, 0, 0, 0, DateTimeKind.Utc), 100_000m, Line("BTC", 1m)); // covers the quarter's first month
        Value(account, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), 200_000m, Line("BTC", 1m));

        FeeSummaryDto fees = await Service().FeesAsync(null, default);

        FirmFeeRow row = fees.Firms.Single(f => f.FirmId == account.FirmId);
        row.AumUsd.ShouldBe(200_000m);
        row.YearlyUsd.ShouldBe(200_000m * 50m / 10_000m);
        decimal expected = 100_000m * 0.005m * 31m / 365m + 200_000m * 0.005m * 30.5m / 365m; // 1 Oct to 1 Nov, then 1 Nov to 1 Dec noon
        row.AccruedThisQuarterUsd.ShouldBe(Math.Round(expected, 2));
        fees.YearlyUsd.ShouldBe(row.YearlyUsd);
        fees.AccruedThisQuarterUsd.ShouldBe(row.AccruedThisQuarterUsd);
    }

    [Fact]
    public async Task Fees_leave_out_closed_accounts_and_accounts_never_valued_and_can_be_limited_to_a_firm()
    {
        RiaAccount a = Account(feeBps: 100m);
        Value(a, Now.AddDays(-1), 10_000m, Line("BTC", 1m));
        RiaAccount closed = Seed.Account(_t.Db, _t.Db.Firms.Single(f => f.Id == a.FirmId));
        closed.Stage = RiaAccountStage.Closed;
        _t.Db.SaveChanges();
        Value(closed, Now.AddDays(-1), 99_000m, Line("BTC", 1m));
        Seed.Account(_t.Db, _t.Db.Firms.Single(f => f.Id == a.FirmId)); // never valued
        RiaAccount other = Account(feeBps: 10m);
        Value(other, Now.AddDays(-1), 500_000m, Line("BTC", 1m));

        FeeSummaryDto all = await Service().FeesAsync(null, default);
        FeeSummaryDto one = await Service().FeesAsync(a.FirmId, default);

        all.Firms.Select(f => f.FirmId).ShouldBe([other.FirmId, a.FirmId]); // by assets, largest first
        all.Firms.Single(f => f.FirmId == a.FirmId).AumUsd.ShouldBe(10_000m);
        one.Firms.ShouldHaveSingleItem().YearlyUsd.ShouldBe(100m);
    }

    [Fact]
    public async Task A_firm_without_valued_accounts_earns_nothing()
    {
        RiaAccount account = Account(feeBps: 100m);

        FirmFeeRow row = (await Service().FeesAsync(account.FirmId, default)).Firms.Single();

        (row.AumUsd, row.YearlyUsd, row.AccruedThisQuarterUsd).ShouldBe((0m, 0m, 0m));
    }
}
