// Copied from Katalepsis Horizen.Ria/DependencyInjection.Worker.cs at commit 9847e4f.
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace KatalepsisFT.Orbit;

public static partial class DependencyInjection
{
    /// <summary>Background work that only runs in RiaExecutionWorker (never in the API host): executor, backtest runner.</summary>
    public static IServiceCollection AddRiaWorker(this IServiceCollection services, IConfiguration configuration)
    {
        RiaPlatformOptions options = RiaPlatformOptions.From(configuration);
        if (!options.Enabled)
        {
            return services;
        }

        AddWorkerExecution(services);
        AddWorkerBacktests(services);
        return services;
    }

    static partial void AddWorkerExecution(IServiceCollection services);

    static partial void AddWorkerBacktests(IServiceCollection services);
}
