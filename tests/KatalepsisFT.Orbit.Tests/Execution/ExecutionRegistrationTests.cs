// Copied from Katalepsis Horizen.Ria.Tests/Execution/ExecutionRegistrationTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Execution.Paper;
using KatalepsisFT.Orbit.Execution.Worker;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Integration.Venues;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Execution;

public class ExecutionRegistrationTests
{
    // Changed from Katalepsis: the switch is the setting ORBIT_ENABLED; ApplyMigrationsOnStartup is no longer read from configuration
    // (it defaults to off: the deploy job applies the migrations), so the "migrate" argument is gone.
    private static IConfiguration Config(bool enabled) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ORBIT_ENABLED"] = enabled.ToString() })
            .Build();

    private static List<Type?> HostedServices(IServiceCollection services) =>
        services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType).ToList();

    [Fact]
    public void Execution_services_and_the_paper_gateway_are_registered_for_the_api_and_the_worker()
    {
        var services = new ServiceCollection();

        services.AddRiaPlatform(Config(enabled: true));

        foreach (Type type in new[]
        {
            typeof(IProposalService),
            typeof(IExecutionControl),
            typeof(IVenueGatewayFactory),
            typeof(PaperVenueGateway),
            typeof(ProposalExecutor),
            typeof(ValuationService),
        })
        {
            services.ShouldContain(d => d.ServiceType == type, type.Name);
        }
    }

    [Fact]
    public void Worker_runs_the_executor_and_the_valuation_job_but_not_the_migrations()
    {
        var services = new ServiceCollection();
        IConfiguration config = Config(enabled: true);

        services.AddRiaPlatform(config);
        services.AddRiaWorker(config);

        List<Type?> hosted = HostedServices(services);
        hosted.ShouldContain(typeof(RiaExecutorHostedService));
        hosted.ShouldContain(typeof(RiaValuationHostedService));
        hosted.ShouldContain(typeof(RiaWorkerHeartbeatService));
        hosted.ShouldNotContain(typeof(Hosting.RiaMigrationHostedService));
    }

    [Fact]
    public void Disabled_worker_runs_nothing()
    {
        var services = new ServiceCollection();
        IConfiguration config = Config(enabled: false);

        services.AddRiaPlatform(config);
        services.AddRiaWorker(config);

        HostedServices(services).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ExecutionMode.Testnet)]
    [InlineData(ExecutionMode.Live)]
    public void Testnet_and_live_have_no_gateway(ExecutionMode mode)
    {
        // Written for Orbit (replaces the Testnet/Live gateway registrations of Katalepsis): there is no venue to trade on here.
        IVenueGatewayFactory factory = new VenueGatewayFactory(new ServiceCollection().BuildServiceProvider());

        Should.Throw<InvalidOperationException>(() => factory.Get(mode)).Message.ShouldBe(PaperOnly.Reason);
    }
}
