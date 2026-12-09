// Copied from Katalepsis Horizen.Ria.Tests/Architecture/RegistrationIsolationTests.cs at commit 9847e4f.
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Architecture;

/// <summary>AddRiaPlatform must only add new registrations and never change existing ones (MediatR included).</summary>
public class RegistrationIsolationTests
{
    private sealed class ExistingBehaviour<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
        where TRequest : notnull
    {
        public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) =>
            next();
    }

    private static ServiceCollection ExistingSystem()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMediatR(cfg =>
        {
            cfg.RegisterServicesFromAssembly(typeof(RegistrationIsolationTests).Assembly);
            cfg.AddBehavior(typeof(IPipelineBehavior<,>), typeof(ExistingBehaviour<,>));
        });
        return services;
    }

    // Changed from Katalepsis: the switch is the setting ORBIT_ENABLED (was RiaPlatform:Enabled).
    private static IConfiguration Config(bool enabled) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ORBIT_ENABLED"] = enabled.ToString() })
            .Build();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Existing_registrations_are_kept_unchanged_and_in_order(bool enabled)
    {
        ServiceCollection services = ExistingSystem();
        List<ServiceDescriptor> before = services.ToList();

        services.AddRiaPlatform(Config(enabled));

        services.Take(before.Count).ShouldBe(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MediatR_core_services_and_pipeline_behaviours_are_not_duplicated(bool enabled)
    {
        ServiceCollection services = ExistingSystem();
        int mediators = services.Count(d => d.ServiceType == typeof(IMediator));
        int senders = services.Count(d => d.ServiceType == typeof(ISender));
        int behaviours = services.Count(d => d.ServiceType == typeof(IPipelineBehavior<,>));

        services.AddRiaPlatform(Config(enabled));

        services.Count(d => d.ServiceType == typeof(IMediator)).ShouldBe(mediators);
        services.Count(d => d.ServiceType == typeof(ISender)).ShouldBe(senders);
        services.Count(d => d.ServiceType == typeof(IPipelineBehavior<,>)).ShouldBe(behaviours);
    }

    [Fact]
    public void Disabled_module_registers_no_background_work()
    {
        ServiceCollection services = ExistingSystem();

        services.AddRiaPlatform(Config(false));
        services.AddRiaWorker(Config(false));

        services.Where(d => d.ServiceType == typeof(IHostedService)).ShouldBeEmpty();
    }

    [Fact]
    public void Api_host_registers_no_background_work_because_migrations_do_not_run_on_startup()
    {
        // Changed from Katalepsis, whose API host registers the migration service: here ApplyMigrationsOnStartup defaults to false
        // (the deploy job applies the migrations) and no setting turns it on.
        ServiceCollection services = ExistingSystem();

        services.AddRiaPlatform(Config(true));

        services.Where(d => d.ServiceType == typeof(IHostedService)).ShouldBeEmpty();
    }
}
