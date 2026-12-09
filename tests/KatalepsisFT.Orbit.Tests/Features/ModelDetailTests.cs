// Copied from Katalepsis Horizen.Ria.Tests/Features/ModelDetailTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Demo;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

/// <summary>What the model page learns from the detail beyond the definition: the requirements of the model.</summary>
public class ModelDetailTests : IDisposable
{
    private readonly RiaTestDb _t = new();

    public ModelDetailTests()
    {
        using RiaDbContext db = _t.NewContext();
        new CatalogueSync(db, TestCatalogue.Stub()).SyncAsync(1, default).GetAwaiter().GetResult();
    }

    public void Dispose() => _t.Dispose();

    private async Task<ModelDetail> Detail(string code)
    {
        int id = await _t.NewContext().Models.Where(m => m.Code == code).Select(m => m.Id).SingleAsync();
        return (await _t.ReadModel().ModelDetailAsync(id, default)).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_static_model_needs_a_spot_wallet_and_prices_of_its_assets()
    {
        ModelRequirementsDto r = (await Detail("core-balanced")).Requirements;

        r.WalletRoles.ShouldBe([WalletRole.Spot]);
        r.SpotAssets.ShouldBe(["BTC", "ETH", "SOL"]);
        r.CashAsset.ShouldBe("USDC");
        r.FundingAssets.ShouldBeEmpty();
        r.OptionUnderlyings.ShouldBeEmpty();
        r.NeedsMarketCaps.ShouldBeFalse();
        r.HistoryDays.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task A_perp_model_needs_a_perp_wallet_and_funding_of_its_hedged_assets()
    {
        ModelRequirementsDto r = (await Detail("btc-basis-yield")).Requirements;

        r.WalletRoles.ShouldBe([WalletRole.Spot, WalletRole.Perp]);
        r.FundingAssets.ShouldBe(["BTC"]);
        r.OptionUnderlyings.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_overlay_resolves_its_base_model_so_the_requirements_cover_the_whole_chain()
    {
        ModelRequirementsDto r = (await Detail("core-tail-hedge")).Requirements;

        r.WalletRoles.ShouldBe([WalletRole.Spot, WalletRole.Options]);
        r.SpotAssets.ShouldContain("BTC");
        r.SpotAssets.ShouldContain("ETH");
        r.SpotAssets.ShouldContain("SOL");
        r.OptionUnderlyings.ShouldBe(["BTC"]);
        r.HistoryDays.ShouldBeGreaterThanOrEqualTo(36);
        r.UnresolvedBaseModels.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_index_model_needs_market_caps()
    {
        (await Detail("top10-cap")).Requirements.NeedsMarketCaps.ShouldBeTrue();
    }
}
