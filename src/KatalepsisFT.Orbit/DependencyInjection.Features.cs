// Copied from Katalepsis Horizen.Ria/DependencyInjection.Features.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Demo;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Integration;
using KatalepsisFT.Orbit.Integration.Wallets;
using Microsoft.Extensions.DependencyInjection;

namespace KatalepsisFT.Orbit;

public static partial class DependencyInjection
{
    /// <summary>A1: read model, catalogue sync and demo seeding (MediatR handlers are registered by AddRiaPlatform).</summary>
    static partial void AddFeatures(IServiceCollection services)
    {
        services.AddScoped<RiaReadModel>();
        services.AddScoped<CatalogueSync>();
        services.AddScoped<DirectIndexing.DirectIndexService>();
        services.AddScoped<Tax.TaxService>();
        services.AddScoped<Statements.StatementService>();
        services.AddScoped<Tax.HarvestService>();
        services.AddScoped<DemoMarketSource>();
        services.AddScoped<DemoSettlement>();
        services.AddScoped<DemoSeeder>();
    }

    /// <summary>Wallets: none can be linked in this version (paper only).</summary>
    static partial void AddIntegrationWallets(IServiceCollection services)
    {
        services.AddScoped<IExistingWalletReader, NoExistingWallets>();
    }
}
