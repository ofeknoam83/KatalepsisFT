// Copied from Katalepsis Horizen.Ria.Tests/Features/InputRulesTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Models;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

/// <summary>Security review L6: user-supplied tickers end up in venue and market-data query strings.</summary>
public class InputRulesTests
{
    [Theory]
    [InlineData("BTC", true)]
    [InlineData("usdc", true)]
    [InlineData("1INCH", true)]
    [InlineData("B", false)]
    [InlineData("BTC&limit=1000", false)]
    [InlineData("ETH/USDT", false)]
    [InlineData("ABCDEFGHIJKLMNOPQ", false)]
    public void Tickers_are_2_to_16_letters_or_digits(string ticker, bool valid) => InputRules.IsTicker(ticker).ShouldBe(valid);

    [Fact]
    public void Lists_longer_than_the_limit_are_refused() =>
        InputRules.Tickers(Enumerable.Range(0, InputRules.MaxListSize + 1).Select(i => $"T{i}"), "Universe").ShouldNotBeNull();

    [Fact]
    public void Definition_with_an_injected_ticker_is_refused()
    {
        var definition = new ModelDefinition
        {
            Rule = ModelRules.Static,
            Weights = new Dictionary<string, decimal> { ["BTC&interval=1m"] = 0.5m, ["USDC"] = 0.5m },
        };

        DefinitionValidator.Validate(definition)!.ShouldContain("not a valid ticker");
    }

    [Fact]
    public void Definition_with_a_bad_perp_asset_or_underlying_is_refused()
    {
        var perp = new ModelDefinition
        {
            Rule = ModelRules.Static,
            Weights = new Dictionary<string, decimal> { ["BTC"] = 1m },
            Perp = new PerpSleeve { Mode = "basis", Assets = ["BTC USDT"] },
        };
        var option = new ModelDefinition
        {
            Rule = ModelRules.Static,
            Weights = new Dictionary<string, decimal> { ["BTC"] = 1m },
            Options = new OptionSleeve { Strategy = "covered_call", Underlying = "../BTC" },
        };

        DefinitionValidator.Validate(perp)!.ShouldContain("Perp assets");
        DefinitionValidator.Validate(option)!.ShouldContain("Option underlying");
    }

    [Theory]
    [InlineData("BTC")]
    [InlineData("EURC")]
    public void Definition_with_a_non_usd_cash_asset_is_refused(string cashAsset)
    {
        var definition = new ModelDefinition
        {
            Rule = ModelRules.Static,
            CashAsset = cashAsset,
            Weights = new Dictionary<string, decimal> { ["ETH"] = 0.5m, [cashAsset] = 0.5m },
        };

        DefinitionValidator.Validate(definition)!.ShouldContain("USD stablecoin");
    }

    [Fact]
    public void Definition_with_a_usd_stablecoin_cash_asset_is_accepted()
    {
        var definition = new ModelDefinition
        {
            Rule = ModelRules.Static,
            CashAsset = "usdt",
            Weights = new Dictionary<string, decimal> { ["BTC"] = 0.5m, ["USDT"] = 0.5m },
        };

        DefinitionValidator.Validate(definition).ShouldBeNull();
    }

    [Fact]
    public void Perp_mode_without_a_calculator_is_refused()
    {
        var definition = new ModelDefinition
        {
            Rule = ModelRules.Static,
            Weights = new Dictionary<string, decimal> { ["BTC"] = 1m },
            Perp = new PerpSleeve { Mode = "long_short_momentum", Assets = ["BTC"] },
        };

        DefinitionValidator.Validate(definition)!.ShouldContain("Unknown perp sleeve mode");
    }

    [Theory]
    [InlineData("BTC", "USD stablecoin")]
    [InlineData("USDC", null)]
    [InlineData(null, null)]
    public void Account_cash_asset_must_be_a_usd_stablecoin(string? cashAsset, string? expectedError)
    {
        var input = new KatalepsisFT.Orbit.Features.Accounts.AccountInput(1, "Account", default, null, false, false, null, cashAsset, 0m, 0m, null);

        string? error = KatalepsisFT.Orbit.Features.Accounts.SaveAccountCommandHandler.Validate(input);

        if (expectedError is null)
        {
            error.ShouldBeNull();
        }
        else
        {
            error!.ShouldContain(expectedError);
        }
    }

    [Theory]
    [InlineData("sqrt", "monthly", 3)]
    [InlineData("cap", "monthy", 3)]
    [InlineData("cap", "monthly", 101)]
    public void Index_rules_the_engine_would_silently_replace_are_refused(string weighting, string reconstitution, int buffer)
    {
        var definition = new ModelDefinition
        {
            Rule = ModelRules.Index,
            Weights = new Dictionary<string, decimal>(),
            Index = new IndexRules { Weighting = weighting, Reconstitution = reconstitution, BufferRanks = buffer },
        };

        DefinitionValidator.Validate(definition).ShouldNotBeNull();
        DefinitionValidator.Validate(new ModelDefinition { Rule = ModelRules.Index, Index = new IndexRules { Weighting = "SQRT_CAP" } }).ShouldBeNull();
    }

    [Theory]
    [InlineData("window", 0)]
    [InlineData("slow", 1500)]
    [InlineData("lookback", 2147483648)]
    [InlineData("fast", 20.5)]
    public void Window_parameters_outside_the_market_data_range_are_refused(string key, double value)
    {
        var definition = new ModelDefinition
        {
            Rule = ModelRules.TrendMa,
            Weights = new Dictionary<string, decimal> { ["BTC"] = 1m },
            Parameters = new Dictionary<string, decimal> { [key] = (decimal)value },
        };

        DefinitionValidator.Validate(definition)!.ShouldContain("whole number of days");
    }

    [Fact]
    public void Option_moneyness_delta_and_roll_days_are_range_checked()
    {
        ModelDefinition Options(Action<OptionSleeve> set)
        {
            var sleeve = new OptionSleeve { Strategy = "covered_call", Underlying = "BTC", TenorDays = 30 };
            set(sleeve);
            return new ModelDefinition { Rule = ModelRules.Static, Weights = new Dictionary<string, decimal> { ["BTC"] = 1m }, Options = sleeve };
        }

        DefinitionValidator.Validate(Options(o => o.CallMoneyness = 0m))!.ShouldContain("moneyness");
        DefinitionValidator.Validate(Options(o => o.PutDelta = 1m))!.ShouldContain("delta");
        DefinitionValidator.Validate(Options(o => o.RollDaysBeforeExpiry = 30))!.ShouldContain("roll days");
        DefinitionValidator.Validate(Options(o => o.CallMoneyness = 1.1m)).ShouldBeNull();
    }
}
