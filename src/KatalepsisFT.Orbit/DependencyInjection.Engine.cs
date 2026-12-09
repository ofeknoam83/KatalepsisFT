// Copied from Katalepsis Horizen.Ria/DependencyInjection.Engine.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Integration.MarketData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KatalepsisFT.Orbit;

/// <summary>Area A2 (engine and market data). Only adds new service types of this module.</summary>
public static partial class DependencyInjection
{
    static partial void AddEngine(IServiceCollection services)
    {
        services.TryAddSingleton<IModelCatalogue, ModelCatalogue>();
        foreach (ITargetCalculator calculator in TargetEngine.DefaultCalculators())
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(ITargetCalculator), calculator.GetType()));
        }

        services.TryAddSingleton<ITargetEngine, TargetEngine>();
    }

    static partial void AddIntegrationMarketData(IServiceCollection services) => MarketDataRegistration.Register(services);
}
