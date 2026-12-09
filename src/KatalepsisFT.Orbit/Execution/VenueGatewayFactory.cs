// Copied from Katalepsis Horizen.Ria/Execution/VenueGatewayFactory.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution.Paper;
using KatalepsisFT.Orbit.Integration.Venues;
using Microsoft.Extensions.DependencyInjection;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>Returns the gateway of a mode. Live and Testnet gateways are only resolved when asked for, so Paper never needs the venue clients.</summary>
public sealed class VenueGatewayFactory(IServiceProvider services) : IVenueGatewayFactory
{
    public IVenueGateway Get(ExecutionMode mode) =>
        mode switch
        {
            ExecutionMode.Paper => services.GetRequiredService<PaperVenueGateway>(),
            // Katalepsis resolves its testnet and live venue gateways here. This system has none for Orbit yet.
            ExecutionMode.Testnet or ExecutionMode.Live => throw new InvalidOperationException(PaperOnly.Reason),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown execution mode."),
        };
}

/// <summary>Best bid and ask on the venue, in the venue's price units for the instrument.</summary>
public sealed record VenueQuote(decimal Bid, decimal Ask)
{
    public decimal Mid => (Bid + Ask) / 2m;
}

/// <summary>Implemented by venue gateways that can quote, so the executor can price limit orders at mid ± a small offset.</summary>
public interface IVenueQuoteSource
{
    Task<VenueQuote?> GetQuoteAsync(VenueOrderRequest request, CancellationToken cancellationToken);
}

/// <summary>Executor and valuation timings. Defaults suit production; tests set the waits to zero.</summary>
public sealed class ExecutionTimings
{
    /// <summary>How long a live/testnet child order may work before it is cancelled and replaced.</summary>
    public TimeSpan ChildOrderTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan StatusPollInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Wait after a failed placement before the next attempt.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Spread live/testnet slices over the parent's TWAP window; Paper never waits.</summary>
    public bool SpreadSlicesOverTwapWindow { get; init; } = true;
    public int MinutesPerSlice { get; init; } = 5;
    public int MaxSlices { get; init; } = 12;

    /// <summary>A slice is never planned smaller than this notional (venue minimums are around 5–15 USD).</summary>
    public decimal MinSliceNotionalUsd { get; init; } = 50m;

    /// <summary>Limit offset from mid on the first attempt of a slice; later attempts cross the spread.</summary>
    public decimal PriceOffsetBps { get; init; } = 5m;

    /// <summary>Stop a parent order when the venue mid moved further than this from the proposal's reference price (unless the order sets its own).</summary>
    public decimal MaxPriceDeviation { get; init; } = 0.05m;

    /// <summary>How often the quote is re-read while a parent order is paused by its pause price.</summary>
    public TimeSpan PausePollInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Hard ceiling on the slices an explicit slice size may ask for.</summary>
    public int MaxExplicitSlices { get; init; } = 1000;
    public int MaxConsecutiveFailures { get; init; } = 3;

    /// <summary>Remaining quantity worth less than this (USD) counts as filled.</summary>
    public decimal DustUsd { get; init; } = 1m;

    /// <summary>
    /// Added here. Buys are sized to the cash the sells should bring in at the proposal's prices, so in an account
    /// that holds no cash the last buy comes up short whenever prices move against it between proposal and fill.
    /// A paper buy left short by no more than this share of the account's value is complete: it bought what the
    /// cash could pay, and the order says by how much it was reduced. A larger shortfall still ends the order unfilled.
    /// </summary>
    public decimal CashShortfallTolerance { get; init; } = 0.0005m;
    public int MaxConcurrentProposals { get; init; } = 4;
    public TimeSpan ValuationInterval { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan ValuationStartDelay { get; init; } = TimeSpan.FromMinutes(1);
}
