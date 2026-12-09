// Copied from Katalepsis Horizen.Ria/Features/Common/RiaRules.cs at commit 9847e4f.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Persistence;

namespace KatalepsisFT.Orbit.Features.Common;

/// <summary>Bounds on user-supplied tickers and lists (tickers end up in venue and market-data query strings).</summary>
public static class InputRules
{
    public const int MaxListSize = 100;

    private static readonly System.Text.RegularExpressions.Regex Ticker = new(
        "^[A-Za-z0-9]{2,16}$",
        System.Text.RegularExpressions.RegexOptions.Compiled
    );

    public static bool IsTicker(string? value) => value is not null && Ticker.IsMatch(value.Trim());

    /// <summary>Null when every ticker is valid and the list is not too long; otherwise the error message.</summary>
    public static string? Tickers(IEnumerable<string>? values, string what)
    {
        List<string> list = (values ?? []).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
        if (list.Count > MaxListSize)
        {
            return $"{what}: at most {MaxListSize} entries.";
        }

        string? bad = list.FirstOrDefault(v => !IsTicker(v));
        return bad is null ? null : $"{what}: \"{Truncate(bad)}\" is not a valid ticker (2-16 letters or digits).";
    }

    private static string Truncate(string value) => value.Length > 20 ? value[..20] + "…" : value;
}

/// <summary>Drift classification of design §6.</summary>
public static class DriftRules
{
    /// <summary>Half-width of the "at edge" zone around the band, in percentage points.</summary>
    public const decimal EdgePp = 0.05m;

    /// <summary>
    /// Drift per line = weight − targetWeight (pp). InBand when the largest absolute drift is below band − 0.05 pp,
    /// AtEdge within 0.05 pp of the band (either side), OutOfBand beyond band + 0.05 pp.
    /// </summary>
    public static (decimal MaxDriftPp, DriftStatus Status) Classify(IEnumerable<HoldingLine> lines, decimal band)
    {
        decimal maxDriftPp = lines
            .Where(l => l.TargetWeight is not null)
            .Select(l => Math.Abs(DriftPp(l) ?? 0m))
            .DefaultIfEmpty(0m)
            .Max();
        maxDriftPp = Math.Round(maxDriftPp, 4);
        decimal bandPp = band * 100m;
        DriftStatus status =
            maxDriftPp < bandPp - EdgePp ? DriftStatus.InBand
            : maxDriftPp <= bandPp + EdgePp ? DriftStatus.AtEdge
            : DriftStatus.OutOfBand;
        return (maxDriftPp, status);
    }

    public static decimal? DriftPp(HoldingLine line) =>
        line.TargetWeight is null ? null : Math.Round((line.Weight - line.TargetWeight.Value) * 100m, 4);
}

/// <summary>
/// Required approvals of design §6: one explicit approval for a proposal, a model version or the Live switch. The approver may be
/// the maker; a person still decides at most once per subject.
/// </summary>
public static class ApprovalRules
{
    public const int ModelVersionApprovals = 1;
    public const int LiveSwitchApprovals = 1;

    public static int ForProposal(ExecutionMode mode) => 1;

    /// <summary>The current rule, whatever the proposal row says (rows written under the old two-person rule still need one).</summary>
    public static int ForProposal(RiaProposal proposal) => ForProposal(proposal.Mode);

    /// <summary>Distinct approving users.</summary>
    public static int CountApprovals(IEnumerable<RiaApproval> approvals) =>
        approvals.Where(a => a.Decision == ApprovalDecision.Approved).Select(a => a.UserId).Distinct().Count();

    public static ApprovalDto ToDto(RiaApproval a) => new(a.Id, a.UserId, a.UserName, a.Decision, a.Comment, a.CreatedAt);
}

public static class DefinitionHash
{
    /// <summary>Lowercase hex SHA-256 of the exact definition JSON string (UTF-8).</summary>
    public static string Compute(string definitionJson) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definitionJson))).ToLowerInvariant();
}

public static class AuditTypes
{
    public const string Firm = "Firm";
    public const string Account = "Account";
    public const string Model = "Model";
    public const string ModelVersion = "ModelVersion";
    public const string Proposal = "Proposal";
    public const string Halt = "Halt";
    public const string Execution = "Execution";
    public const string Backtest = "Backtest";
    public const string Demo = "Demo";
    public const string Catalogue = "Catalogue";

    public const string LiveSwitchRequested = "LiveSwitchRequested";
    public const string LiveSwitchApproved = "LiveSwitchApproved";
    public const string LiveSwitchCompleted = "LiveSwitchCompleted";
    public const string LiveSwitchCancelled = "LiveSwitchCancelled";
}

public static class RiaAudit
{
    /// <summary>Adds an audit row to the context; it is saved together with the change it describes.</summary>
    public static RiaAuditEvent Add(
        RiaDbContext db,
        string type,
        string subjectType,
        int subjectId,
        int userId,
        object? payload = null,
        DateTime? at = null
    )
    {
        var audit = new RiaAuditEvent
        {
            Type = type,
            SubjectType = subjectType,
            SubjectId = subjectId,
            UserId = userId,
            PayloadJson = payload is null ? "{}" : JsonSerializer.Serialize(payload, payload.GetType(), RiaJson.Options),
            CreatedAt = at ?? DateTime.UtcNow,
        };
        db.AuditEvents.Add(audit);
        return audit;
    }
}

public static class RiaDbExtensions
{
    /// <summary>Runs <paramref name="work"/> in a transaction (or the ambient one), so a change and its audit row commit together.</summary>
    public static async Task InTransactionAsync(this RiaDbContext db, Func<Task> work, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            await work();
            return;
        }

        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);
        await work();
        await tx.CommitAsync(ct);
    }
}

/// <summary>What a model definition needs from an account and where it can run.</summary>
public static class ModelTraits
{
    public static readonly IReadOnlyList<string> SpotVenues =
        ["CoinbasePrime", "CoinbaseExchange", "Binance", "OKX", "Bybit", "Kucoin"];

    public static readonly IReadOnlyList<string> PerpVenues = ["Binance", "Bybit", "OKX", "Kucoin"];

    public static readonly IReadOnlyList<string> OptionVenues = ["DeribitTestnet"];

    public static bool RequiresDerivatives(ModelDefinition d) => d.Perp is not null;

    public static bool RequiresOptions(ModelDefinition d) => d.Options is not null;

    public static IReadOnlyList<string> Venues(ModelDefinition d) =>
        RequiresOptions(d) ? OptionVenues
        : RequiresDerivatives(d) ? PerpVenues
        : SpotVenues;

    public static ModelDefinition Parse(string? json)
    {
        try
        {
            return RiaJson.Deserialize<ModelDefinition>(json ?? string.Empty);
        }
        catch (JsonException)
        {
            return new ModelDefinition();
        }
    }
}
