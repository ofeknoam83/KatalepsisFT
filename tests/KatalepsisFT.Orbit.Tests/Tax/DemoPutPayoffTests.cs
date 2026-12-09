// Written here, not copied from Katalepsis.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.Features;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Tax;

/// <summary>
/// DemoSeeder.WeeklyReturn paid a long put on every week the underlying did not rise (Katalepsis), so an account holding
/// one grew about 10% a week: about 1,000 times over the seeded history. A put pays only when the fall is deeper than its
/// distance out of the money.
/// </summary>
public class DemoPutPayoffTests(SeededDemoFixture seeded) : IClassFixture<SeededDemoFixture>
{
    private static readonly string[] PutStrategies = ["collar", "protective_put", "tail_hedge", "cash_secured_put", "put_spread"];

    private async Task<List<(string Name, string Code, List<decimal> Navs)>> AccountsAsync(Func<ModelDefinition, bool> filter)
    {
        await using RiaDbContext db = seeded.Db.NewContext();
        var rows = await (
            from s in db.Subscriptions.AsNoTracking()
            join a in db.Accounts.AsNoTracking() on s.AccountId equals a.Id
            join v in db.ModelVersions.AsNoTracking() on s.ModelVersionId equals v.Id
            join m in db.Models.AsNoTracking() on s.ModelId equals m.Id
            where a.IsDemo && s.EndedAt == null
            select new { s.AccountId, a.Name, m.Code, v.DefinitionJson }
        ).ToListAsync();
        var result = new List<(string, string, List<decimal>)>();
        foreach (var row in rows.Where(r => filter(RiaJson.Deserialize<ModelDefinition>(r.DefinitionJson))))
        {
            List<decimal> navs = (await db.PositionSnapshots.AsNoTracking().Where(p => p.AccountId == row.AccountId).OrderBy(p => p.AsOf).Select(p => p.NavUsd).ToListAsync());
            result.Add((row.Name, row.Code, navs));
        }

        return result;
    }

    private static bool HoldsPuts(ModelDefinition d) => d.Options is { } o && PutStrategies.Contains(o.Strategy, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public async Task There_are_seeded_accounts_on_put_holding_models_including_the_collar()
    {
        var accounts = await AccountsAsync(HoldsPuts);

        accounts.ShouldContain(a => a.Code == "bitcoin-collar");
        accounts.ShouldContain(a => a.Code == "core-tail-hedge" || a.Code.Contains("tail", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Accounts_holding_puts_stay_within_a_sane_multiple_of_their_start_and_do_not_only_go_up()
    {
        var accounts = await AccountsAsync(HoldsPuts);

        foreach ((string name, string code, List<decimal> navs) in accounts)
        {
            navs.Count.ShouldBeGreaterThan(20, name);
            decimal ratio = navs[^1] / navs[0];
            ratio.ShouldBeInRange(0.2m, 5m, $"{name} ({code}) went from {navs[0]:0} to {navs[^1]:0}");
            Enumerable.Range(1, navs.Count - 1).Any(i => navs[i] < navs[i - 1]).ShouldBeTrue($"{name} ({code}) never lost a week: it grows monotonically");
        }
    }

    [Fact]
    public async Task No_seeded_account_grows_or_shrinks_beyond_a_sane_multiple()
    {
        var accounts = await AccountsAsync(_ => true);

        accounts.ShouldNotBeEmpty();
        foreach ((string name, string code, List<decimal> navs) in accounts)
        {
            navs.ShouldAllBe(n => n > 0m, $"{name} ({code})");
            (navs[^1] / navs[0]).ShouldBeInRange(0.1m, 10m, $"{name} ({code}) went from {navs[0]:0} to {navs[^1]:0}");
        }
    }
}
