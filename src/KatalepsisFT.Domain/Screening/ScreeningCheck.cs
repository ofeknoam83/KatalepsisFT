using KatalepsisFT.Domain.Funds;

namespace KatalepsisFT.Domain.Screening;

public enum ScreeningKind
{
    Address = 1,
    Transfer = 2,
}

/// <summary>The family of chains an address or a transaction hash belongs to, told from how it is written.</summary>
public enum ScreeningNetwork
{
    /// <summary>Ethereum and the chains that share its address format.</summary>
    Evm = 1,
    Bitcoin = 2,
    Tron = 3,
    Solana = 4,

    /// <summary>Any other chain. Such an address can still be looked for in a sanctions list.</summary>
    Other = 5,
}

public enum ScreeningState
{
    /// <summary>The provider answered and found nothing.</summary>
    Clear = 1,

    /// <summary>The provider answered and found something a person has to look at.</summary>
    Flagged = 2,

    /// <summary>The provider did not answer, or not completely. Never shown or counted as clear.</summary>
    CouldNotScreen = 3,
}

/// <summary>How serious the provider says the finding is. A provider that only knows lists gives Severe for a listed address and nothing otherwise.</summary>
public enum ScreeningRisk
{
    Low = 1,
    Medium = 2,
    High = 3,
    Severe = 4,
}

public enum ReviewState
{
    /// <summary>Nothing was flagged, so there is nothing to decide.</summary>
    NotNeeded = 0,
    Open = 1,

    /// <summary>A person looked at the flag and recorded why it is acceptable.</summary>
    Cleared = 2,

    /// <summary>A person looked at the flag and handed it on as a real concern.</summary>
    Escalated = 3,
}

public enum ScreeningActionKind
{
    Checked = 1,
    Assigned = 2,
    Commented = 3,
    Cleared = 4,
    Escalated = 5,

    /// <summary>A later check gave a different result from the one before.</summary>
    ResultChanged = 6,
}

/// <summary>
/// One address or one transfer put to the screening provider, the answer that came back, and what a person decided
/// about it. A wallet connection has one check that is run again every day; a check a person asks for is run once.
/// </summary>
public class ScreeningCheck
{
    public long Id { get; set; }
    public int FundId { get; set; }
    public Fund Fund { get; set; } = null!;

    /// <summary>The wallet connection this check follows; null for a check a person asked for, or once the connection is removed.</summary>
    public int? ConnectionId { get; set; }

    /// <summary>What the check is about in the fund's own words, such as the manager and the wallet's label.</summary>
    public string? Subject { get; set; }
    public ScreeningKind Kind { get; set; }
    public ScreeningNetwork Network { get; set; }

    /// <summary>The chain a transfer was found on.</summary>
    public string? Chain { get; set; }

    /// <summary>The address, or the hash of the transfer.</summary>
    public required string Reference { get; set; }

    /// <summary>The provider that gave the answer.</summary>
    public required string Provider { get; set; }

    /// <summary>True when the answer came from a provider's test environment and says nothing about the real address.</summary>
    public bool IsSandbox { get; set; }
    public ScreeningState State { get; set; }
    public ScreeningRisk? Risk { get; set; }

    /// <summary>True when the address, or an address in the transfer, is itself on a sanctions list.</summary>
    public bool Sanctioned { get; set; }

    /// <summary>The result in one sentence; for a check that could not be done, why.</summary>
    public required string Summary { get; set; }

    /// <summary>What was found, which addresses were looked at and which sources answered, as JSON.</summary>
    public string? DetailJson { get; set; }

    /// <summary>True for the check that follows a wallet connection; false for one a person asked for.</summary>
    public bool Automatic { get; set; }
    public string? RequestedBy { get; set; }
    public DateTimeOffset RequestedAt { get; set; }

    /// <summary>When the provider was last asked.</summary>
    public DateTimeOffset CheckedAt { get; set; }
    public ReviewState Review { get; set; }
    public int? AssigneeUserId { get; set; }
    public string? AssigneeName { get; set; }
    public string? ReviewedBy { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public List<ScreeningAction> Actions { get; set; } = [];

    /// <summary>Changes on every save, so two people deciding the same review at the same moment cannot both succeed.</summary>
    public uint Version { get; set; }

    /// <summary>
    /// Set when an address this check involves was listed after the check was made: it must be run again. Cleared
    /// once it has been, or once it has been tried for long enough; each check has its own time, so a newer listing
    /// does not keep an older check waiting.
    /// </summary>
    public DateTimeOffset? RescreenSince { get; set; }

    public bool WaitsForReview => State == ScreeningState.Flagged && Review == ReviewState.Open;

    public ScreeningAction Record(ScreeningActionKind kind, DateTimeOffset at, int? userId, string? userName, string? note = null)
    {
        ScreeningAction action = new() { Kind = kind, At = at, UserId = userId, UserName = userName, Note = note };
        Actions.Add(action);
        return action;
    }
}

/// <summary>The history of a check. A null user is the system.</summary>
public class ScreeningAction
{
    public long Id { get; set; }
    public long CheckId { get; set; }
    public ScreeningCheck Check { get; set; } = null!;
    public ScreeningActionKind Kind { get; set; }
    public DateTimeOffset At { get; set; }
    public int? UserId { get; set; }
    public string? UserName { get; set; }
    public string? Note { get; set; }
}

/// <summary>One address a sanctions list names, as last loaded from the list's publisher.</summary>
public class SanctionedAddress
{
    public int Id { get; set; }

    /// <summary>The list, such as "OFAC SDN".</summary>
    public required string List { get; set; }

    /// <summary>The currency the list files the address under. The same address can be filed under several.</summary>
    public required string Currency { get; set; }
    public required string Address { get; set; }

    /// <summary>The address in the form it is compared in: lower case where the chain ignores case, unchanged otherwise.</summary>
    public required string AddressKey { get; set; }
    public required string EntityName { get; set; }

    /// <summary>The publisher's own number for the listed person or organisation.</summary>
    public int EntityId { get; set; }
    public string? Program { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }

    /// <summary>
    /// The form two spellings of one address share. An address that starts with 0x means the same in any case. So
    /// does a Bitcoin address that starts with bc1, which is written all in one case. Every other format is
    /// case-sensitive, where a different case is a different address: that includes a Solana address that happens
    /// to start with "bc1", which mixes cases as a Bitcoin one never does.
    /// </summary>
    public static string KeyOf(string address)
    {
        string trimmed = address.Trim();
        bool anyCase =
            trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            || (trimmed.StartsWith("bc1", StringComparison.OrdinalIgnoreCase) && (trimmed == trimmed.ToLowerInvariant() || trimmed == trimmed.ToUpperInvariant()));
        return anyCase ? trimmed.ToLowerInvariant() : trimmed;
    }
}

/// <summary>When a sanctions list was last loaded, and whether the latest attempt worked.</summary>
public class SanctionsList
{
    public int Id { get; set; }
    public required string Name { get; set; }

    /// <summary>When the list was last loaded completely. Checks against a list loaded too long ago are refused.</summary>
    public DateTimeOffset? LoadedAt { get; set; }
    public DateTimeOffset? AttemptedAt { get; set; }

    /// <summary>Why the latest attempt failed; null when it worked.</summary>
    public string? Error { get; set; }
    public int Addresses { get; set; }

    /// <summary>
    /// Earlier checks have been matched against every address first seen up to this time. Addresses seen later still
    /// wait for that, whichever process loaded them and however often the work was interrupted.
    /// </summary>
    public DateTimeOffset? RecheckedThrough { get; set; }

    /// <summary>Changes on every save. A load that started before another one finished is told so when it saves, and is dropped.</summary>
    public uint Version { get; set; }
}
