// Copied from Katalepsis Horizen.Ria/RiaPlatformOptions.cs at commit 9847e4f.
namespace KatalepsisFT.Orbit;

/// <summary>Orbit's settings. Everything defaults to off / safe.</summary>
public sealed class RiaPlatformOptions
{
    public const string SectionName = "RiaPlatform";

    /// <summary>The setting that turns Orbit on: ORBIT_ENABLED=true. This system's settings are plain environment values.</summary>
    public const string EnabledKey = "ORBIT_ENABLED";

    public static RiaPlatformOptions From(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        RiaPlatformOptions options = new();
        Apply(configuration, options);
        return options;
    }

    public static void Apply(Microsoft.Extensions.Configuration.IConfiguration configuration, RiaPlatformOptions options)
    {
        string? enabled = configuration[EnabledKey];
        options.Enabled = string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase) || enabled == "1";
    }

    /// <summary>
    /// Master switch. False (the default, also when the section is missing) means the module registers nothing
    /// that runs on its own: no migrations, no background work, API endpoints answer 404.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Apply RiaDbContext migrations when a host starts. Off here: the deploy job applies them once, before the two
    /// web instances start, as it does for the rest of the schema.
    /// </summary>
    public bool ApplyMigrationsOnStartup { get; set; }

    /// <summary>Live mode caps per account unless the account sets lower ones.</summary>
    public decimal MaxLiveOrderUsd { get; set; } = 25_000m;
    public decimal MaxLiveDailyNotionalUsd { get; set; } = 250_000m;

    /// <summary>Simulated cost in Paper mode (fee + half spread), in basis points.</summary>
    public decimal PaperCostBps { get; set; } = 10m;

    /// <summary>Executor poll interval in seconds (RiaExecutionWorker).</summary>
    public int ExecutorPollSeconds { get; set; } = 10;
}
