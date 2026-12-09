// Copied from Katalepsis Horizen.Ria/Engine/Sleeves/SleeveCalculatorBase.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine.Calculators;

namespace KatalepsisFT.Orbit.Engine.Sleeves;

/// <summary>A perp or option sleeve: adds perp weights or option legs on top of already computed spot targets.</summary>
public interface ISleeveCalculator : ITargetCalculator
{
    /// <summary>Adds the sleeve to <paramref name="target"/> (its spot weights are final and are not changed).</summary>
    void Apply(ModelDefinition definition, MarketSnapshot market, AccountState account, TargetPortfolio target);
}

/// <summary>
/// Called on its own (outside the engine) a sleeve uses the definition's static weights as the spot targets.
/// The engine calls <see cref="Apply"/> with the resolved base rule instead.
/// </summary>
public abstract class SleeveCalculatorBase : ISleeveCalculator
{
    public abstract string Key { get; }

    public TargetPortfolio Calculate(ModelDefinition definition, MarketSnapshot market, AccountState account)
    {
        TargetPortfolio target = new StaticCalculator().Calculate(definition, market, account);
        Apply(definition, market, account, target);
        return target;
    }

    public abstract void Apply(ModelDefinition definition, MarketSnapshot market, AccountState account, TargetPortfolio target);
}
