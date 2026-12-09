// Copied from Katalepsis Horizen.Ria.Tests/Features/DefinitionCanonicalTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Models;
using KatalepsisFT.Orbit.Tests.Engine;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

/// <summary>
/// Definitions are canonicalised when they enter through the API: the engine looks assets up by exact key, so a
/// lower-case "btc" weight used to make the basis sleeve find no BTC and silently skip the hedge.
/// </summary>
public sealed class DefinitionCanonicalTests : IDisposable
{
    private readonly RiaTestDb _t = new();

    public void Dispose() => _t.Dispose();

    private static ModelDefinition LowerCaseBasis() =>
        new()
        {
            Rule = "Static",
            CashAsset = "usdc",
            Weights = new Dictionary<string, decimal> { ["btc"] = 0.95m, ["usdc"] = 0.05m },
            Perp = new PerpSleeve { Mode = "Basis", Assets = ["BTC"], HedgeRatio = 1m },
        };

    [Fact]
    public void Tickers_are_upper_cased_and_dispatch_keys_lower_cased()
    {
        (ModelDefinition? definition, string? error) = DefinitionValidator.Prepare(LowerCaseBasis());

        error.ShouldBeNull();
        definition!.Weights.Keys.ShouldBe(["BTC", "USDC"], ignoreOrder: true);
        definition.CashAsset.ShouldBe("USDC");
        definition.Rule.ShouldBe(ModelRules.Static);
        definition.Perp!.Mode.ShouldBe("basis");
    }

    [Fact]
    public void A_lower_case_basis_model_gets_its_hedge_after_canonicalisation()
    {
        (ModelDefinition? definition, _) = DefinitionValidator.Prepare(LowerCaseBasis());

        TargetPortfolio target = TargetEngine.CreateDefault().Calculate(definition!, EngineTestData.Snapshot(), EngineTestData.Account());

        target.SpotWeights["BTC"].ShouldBe(0.95m);
        target.PerpWeights["BTC"].ShouldBe(-0.95m);
    }

    [Fact]
    public void The_input_definition_is_not_changed()
    {
        ModelDefinition input = LowerCaseBasis();

        DefinitionValidator.Prepare(input);

        input.Weights.ShouldContainKey("btc");
    }

    [Fact]
    public void Weights_that_repeat_an_asset_in_another_case_are_refused()
    {
        ModelDefinition definition = LowerCaseBasis();
        definition.Weights = new Dictionary<string, decimal> { ["BTC"] = 0.5m, ["btc"] = 0.45m, ["USDC"] = 0.05m };

        DefinitionValidator.Validate(definition)!.ShouldContain("more than once");
    }

    [Theory]
    [InlineData("magic")]
    [InlineData("long_short_momentum")]
    [InlineData("perp:basis")]
    public void Unknown_rules_are_refused(string rule)
    {
        var definition = new ModelDefinition { Rule = rule, Weights = new Dictionary<string, decimal> { ["BTC"] = 1m } };

        DefinitionValidator.Validate(definition)!.ShouldContain("Unknown rule");
    }

    [Fact]
    public void Every_accepted_rule_has_a_calculator_and_every_rule_calculator_is_accepted()
    {
        IReadOnlyCollection<string> engineKeys = TargetEngine.CreateDefault().SupportedKeys;
        List<string> ruleKeys = engineKeys.Where(k => !k.Contains(':')).ToList();

        DefinitionValidator.Rules.ShouldBe(ruleKeys, ignoreOrder: true);
    }

    [Fact]
    public void Every_catalogue_model_is_valid_and_already_canonical()
    {
        foreach (var model in new KatalepsisFT.Orbit.Engine.Catalogue.ModelCatalogue().GetModels())
        {
            (ModelDefinition? definition, string? error) = DefinitionValidator.Prepare(model.Definition);

            error.ShouldBeNull(model.Code);
            RiaJson.Serialize(definition).ShouldBe(RiaJson.Serialize(model.Definition), model.Code);
        }
    }

    [Fact]
    public async Task A_model_created_through_the_api_is_stored_canonical()
    {
        var input = new CreateModelInput("lower-case-basis", "Lower-case basis", ModelKind.SpotPerp, null, LowerCaseBasis());

        IRequestEvent result = await new CreateModelCommandHandler(_t.Db, _t.ReadModel(), TestUsers.Admin(1)).Handle(new CreateModelCommand(input), default);

        result.ShouldBeOfType<ContentEvent<ModelDetail>>();
        RiaModelVersion saved = await _t.NewContext().ModelVersions.SingleAsync();
        ModelDefinition stored = RiaJson.Deserialize<ModelDefinition>(saved.DefinitionJson);
        stored.Weights.Keys.ShouldBe(["BTC", "USDC"], ignoreOrder: true);
        stored.Perp!.Assets.ShouldBe(["BTC"]);
    }
}
