using System.Text.RegularExpressions;
using KatalepsisFT.Domain.Screening;

namespace KatalepsisFT.Application.Screening;

/// <summary>One thing the provider found.</summary>
/// <param name="Category">What kind of finding, such as "Sanctions".</param>
/// <param name="Direct">True when the address itself is named; false when it only received from or sent to one that is.</param>
/// <param name="Address">The address the finding is about.</param>
/// <param name="Entity">The listed person or organisation, when the source names one.</param>
/// <param name="Source">Where the finding comes from.</param>
public sealed record ScreeningFinding(string Category, bool Direct, string Address, string? Entity, string Source, string? Program);

/// <summary>An address that takes part in a transfer, and whether it was found on a list.</summary>
public sealed record ScreeningParty(string Address, string Role, bool Listed);

/// <summary>A source the answer rests on.</summary>
/// <param name="AsOf">How fresh the source was; null when it did not answer.</param>
/// <param name="Note">What it covered, or why it did not answer.</param>
public sealed record ScreeningSource(string Name, DateTimeOffset? AsOf, string? Note);

/// <summary>A complete answer from a screening provider. An answer that is not complete is a <see cref="ScreeningException"/>, never this.</summary>
public sealed record ScreeningAnswer(
    bool Flagged,
    ScreeningRisk? Risk,
    bool Sanctioned,
    string Summary,
    ScreeningNetwork Network,
    string? Chain,
    IReadOnlyList<ScreeningFinding> Findings,
    IReadOnlyList<ScreeningParty> Parties,
    IReadOnlyList<ScreeningSource> Sources
);

/// <summary>
/// The provider could not give a complete answer. The check is recorded as "could not screen", unless
/// <see cref="Refused"/> says the request itself cannot be screened (no such transaction, a chain that is not
/// covered), in which case the person is told why and nothing is recorded.
/// </summary>
public sealed class ScreeningException(string message, bool refused = false) : Exception(message)
{
    public bool Refused => refused;

    /// <summary>
    /// The addresses of a transfer that were read before the answer turned out not to be complete. They are kept
    /// with the check, so that a later listing of one of them finds it.
    /// </summary>
    public IReadOnlyList<ScreeningParty> Parties { get; init; } = [];
}

/// <summary>
/// The one contract with whoever answers "is this address, or this transfer, a problem". The first provider knows
/// only public sanctions lists; a vendor that traces funds implements the same contract.
/// </summary>
public interface IScreeningProvider
{
    string Name { get; }

    /// <summary>True when answers come from the vendor's test environment.</summary>
    bool IsSandbox { get; }

    /// <summary>False for a provider that only knows whether an address is itself listed, not where its coins came from.</summary>
    bool TracesFunds { get; }

    Task<ScreeningAnswer> ScreenAddressAsync(ScreeningNetwork network, string address, CancellationToken cancellationToken);

    Task<ScreeningAnswer> ScreenTransferAsync(ScreeningNetwork network, string hash, CancellationToken cancellationToken);

    /// <summary>What the provider checks against and how fresh each source is, for the screen. Never asks an outside system.</summary>
    Task<IReadOnlyList<ScreeningSource>> SourcesAsync(CancellationToken cancellationToken);
}

/// <summary>An address as a sanctions list files it.</summary>
public sealed record ListedAddress(string Currency, string Address, string EntityName, int EntityId, string? Program);

/// <summary>The publisher of a sanctions list. A list that could not be read completely is a <see cref="ScreeningException"/>, never a shorter list.</summary>
public interface ISanctionsListSource
{
    string Name { get; }

    Task<IReadOnlyList<ListedAddress>> LoadAsync(CancellationToken cancellationToken);
}

public sealed record TransferParty(string Address, string Role);

/// <param name="Complete">False when the transfer may involve addresses that were not read.</param>
/// <param name="Unread">Why it is not complete, as a sentence for a person.</param>
public sealed record TransferParties(ScreeningNetwork Network, string Chain, IReadOnlyList<TransferParty> Parties, bool Complete, string? Unread = null);

/// <param name="Listed">The addresses the list names, in lower case.</param>
public sealed record OnChainListAnswer(string Chain, IReadOnlySet<string> Listed);

/// <summary>What the sanctions-list provider reads from public chains.</summary>
public interface IChainReader
{
    /// <summary>Asks the sanctions list kept in a contract on Ethereum-type chains which of these addresses it names.</summary>
    Task<OnChainListAnswer> AskSanctionsListAsync(IReadOnlyCollection<string> addresses, CancellationToken cancellationToken);

    /// <summary>Every address that takes part in a transfer; null when no chain knows the hash.</summary>
    Task<TransferParties?> ReadTransferAsync(ScreeningNetwork network, string hash, CancellationToken cancellationToken);
}

/// <summary>What a person pasted, told apart by how it is written.</summary>
public sealed partial record ScreeningTarget(ScreeningKind Kind, ScreeningNetwork Network, string Reference)
{
    public const string Unreadable = "This is neither an address nor a transaction hash.";

    public static ScreeningTarget? Detect(string? input)
    {
        string text = (input ?? string.Empty).Trim();
        if (EvmAddress().IsMatch(text))
        {
            return new ScreeningTarget(ScreeningKind.Address, ScreeningNetwork.Evm, text);
        }

        if (EvmHash().IsMatch(text))
        {
            return new ScreeningTarget(ScreeningKind.Transfer, ScreeningNetwork.Evm, text.ToLowerInvariant());
        }

        // Bitcoin and Tron write a transaction the same way; the chains are asked in turn.
        if (PlainHash().IsMatch(text))
        {
            return new ScreeningTarget(ScreeningKind.Transfer, ScreeningNetwork.Bitcoin, text.ToLowerInvariant());
        }

        if (TronAddress().IsMatch(text))
        {
            return new ScreeningTarget(ScreeningKind.Address, ScreeningNetwork.Tron, text);
        }

        if (BitcoinAddress().IsMatch(text))
        {
            return new ScreeningTarget(ScreeningKind.Address, ScreeningNetwork.Bitcoin, text);
        }

        if (SolanaAddress().IsMatch(text))
        {
            return new ScreeningTarget(ScreeningKind.Address, ScreeningNetwork.Solana, text);
        }

        if (SolanaSignature().IsMatch(text))
        {
            return new ScreeningTarget(ScreeningKind.Transfer, ScreeningNetwork.Solana, text);
        }

        // Something that starts like an Ethereum address but is not one is a slip of the hand, not another chain.
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Any other chain's address can still be looked for in a sanctions list.
        return OtherAddress().IsMatch(text) ? new ScreeningTarget(ScreeningKind.Address, ScreeningNetwork.Other, text) : null;
    }

    public static string NameOf(ScreeningNetwork network) =>
        network switch
        {
            ScreeningNetwork.Evm => "Ethereum-type chains",
            ScreeningNetwork.Other => "Other chain",
            _ => network.ToString(),
        };

    [GeneratedRegex("^0x[0-9a-fA-F]{40}$")]
    private static partial Regex EvmAddress();

    [GeneratedRegex("^0x[0-9a-fA-F]{64}$")]
    private static partial Regex EvmHash();

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex PlainHash();

    [GeneratedRegex("^T[1-9A-HJ-NP-Za-km-z]{33}$")]
    private static partial Regex TronAddress();

    [GeneratedRegex("^(bc1[0-9a-z]{25,87}|[13][1-9A-HJ-NP-Za-km-z]{25,34})$")]
    private static partial Regex BitcoinAddress();

    [GeneratedRegex("^[1-9A-HJ-NP-Za-km-z]{32,44}$")]
    private static partial Regex SolanaAddress();

    [GeneratedRegex("^[1-9A-HJ-NP-Za-km-z]{80,90}$")]
    private static partial Regex SolanaSignature();

    [GeneratedRegex("^[0-9A-Za-z:_-]{20,110}$")]
    private static partial Regex OtherAddress();
}
