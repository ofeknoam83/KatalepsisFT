// Copied from Katalepsis Horizen.Ria/DependencyInjection.Execution.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Execution.Paper;
using KatalepsisFT.Orbit.Execution.Worker;
using KatalepsisFT.Orbit.Integration.Venues;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KatalepsisFT.Orbit;

// Area A3 (Execution & worker). Registers new service types only; nothing here runs on its own except the hosted
// services in AddWorkerExecution, which only RiaExecutionWorker registers (through AddRiaWorker, when enabled).
public static partial class DependencyInjection
{
    static partial void AddExecution(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ExecutionTimings>();

        services.AddScoped<AccountData>();
        services.AddScoped<MarketSnapshotLoader>();
        services.AddScoped<AccountEvaluator>();
        services.AddScoped<IProposalService, ProposalService>();
        services.AddScoped<IExecutionControl, ExecutionControl>();
        services.AddScoped<PaperVenueGateway>();
        services.AddScoped<IVenueGatewayFactory, VenueGatewayFactory>();
        services.AddScoped<ProposalExecutor>();
        services.AddScoped<ValuationService>();
        services.AddScoped<IAccountValuationService>(sp => sp.GetRequiredService<ValuationService>());
    }

    static partial void AddIntegrationVenues(IServiceCollection services)
    {
        // Paper only: Katalepsis registers its testnet and live venue gateways here.
    }

    static partial void AddWorkerExecution(IServiceCollection services)
    {
        services.AddHostedService<RiaExecutorHostedService>();
        services.AddHostedService<RiaValuationHostedService>();
        services.AddScoped<WorkerHeartbeatWriter>();
        services.AddHostedService<RiaWorkerHeartbeatService>();
    }
}
