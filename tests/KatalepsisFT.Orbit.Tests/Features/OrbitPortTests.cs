// Written for Orbit, not copied: covers the spots where this port differs from Katalepsis Horizen.Ria (settings, status, roles).
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Platform;
using KatalepsisFT.Orbit.Hosting;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

public class OrbitPortTests
{
    private static IConfiguration Config(string? enabled) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(enabled is null ? [] : new Dictionary<string, string?> { [RiaPlatformOptions.EnabledKey] = enabled })
            .Build();

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("yes", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Orbit_is_enabled_only_by_the_ORBIT_ENABLED_setting(string? value, bool expected)
    {
        RiaPlatformOptions.From(Config(value)).Enabled.ShouldBe(expected);
    }

    [Fact]
    public void Migrations_do_not_run_on_startup_by_default_and_the_old_section_is_ignored()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["RiaPlatform:Enabled"] = "true", ["RiaPlatform:ApplyMigrationsOnStartup"] = "true" })
            .Build();

        RiaPlatformOptions options = RiaPlatformOptions.From(config);

        options.ApplyMigrationsOnStartup.ShouldBeFalse();
        options.Enabled.ShouldBeFalse();
    }

    private static async Task<StatusDto> Status(RiaPlatformOptions options, RiaRuntimeState state, int userId)
    {
        var handler = new GetStatusQueryHandler(Options.Create(options), state, TestUsers.Trader(userId));
        IRequestEvent result = await handler.Handle(new GetStatusQuery(), default);
        return result.ShouldBeOfType<ContentEvent<StatusDto>>().GetData();
    }

    [Fact]
    public async Task Status_carries_the_callers_user_id()
    {
        StatusDto status = await Status(new RiaPlatformOptions { Enabled = true }, new RiaRuntimeState(), userId: 42);

        status.UserId.ShouldBe(42);
        status.Enabled.ShouldBeTrue();
    }

    [Fact]
    public async Task Database_is_ready_without_startup_migrations_and_only_after_them_with()
    {
        var state = new RiaRuntimeState();

        (await Status(new RiaPlatformOptions { Enabled = true }, state, 1)).DatabaseReady.ShouldBeTrue();
        (await Status(new RiaPlatformOptions { Enabled = true, ApplyMigrationsOnStartup = true }, state, 1)).DatabaseReady.ShouldBeFalse();
        state.MarkReady();
        (await Status(new RiaPlatformOptions { Enabled = true, ApplyMigrationsOnStartup = true }, state, 1)).DatabaseReady.ShouldBeTrue();
        (await Status(new RiaPlatformOptions { Enabled = false }, state, 1)).DatabaseReady.ShouldBeFalse();
    }

    [Fact]
    public void The_read_only_role_is_this_systems_Viewer()
    {
        Roles.Analyst.ShouldBe("Viewer");
        Roles.Admin.ShouldBe("Admin");
        Roles.Trader.ShouldBe("Trader");
    }

    [Fact]
    public void The_system_accessor_acts_as_user_zero()
    {
        var system = new SystemUserAccessor();

        system.UserId.ShouldBe(0);
        system.User.Identity!.IsAuthenticated.ShouldBeFalse();
    }
}
