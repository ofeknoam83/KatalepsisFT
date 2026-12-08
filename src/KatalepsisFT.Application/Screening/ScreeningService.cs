using System.Text.Json;
using FluentValidation;
using KatalepsisFT.Application.Alerts;
using KatalepsisFT.Application.Connections;
using KatalepsisFT.Application.Live;
using KatalepsisFT.Domain.Alerts;
using KatalepsisFT.Domain.Connections;
using KatalepsisFT.Domain.Screening;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Application.Screening;

public sealed record ScreeningActionDto(ScreeningActionKind Kind, DateTimeOffset At, string? UserName, string? Note);

/// <param name="Subject">For a wallet's check, the manager and the wallet's label.</param>
/// <param name="Automatic">True for the check that follows a wallet connection and is run again every day.</param>
public sealed record ScreeningCheckDto(
    long Id,
    ScreeningKind Kind,
    ScreeningNetwork Network,
    string NetworkName,
    string? Chain,
    string Reference,
    string? Subject,
    int? ConnectionId,
    string Provider,
    bool IsSandbox,
    ScreeningState State,
    ScreeningRisk? Risk,
    bool Sanctioned,
    string Summary,
    IReadOnlyList<ScreeningFinding> Findings,
    IReadOnlyList<ScreeningParty> Parties,
    IReadOnlyList<ScreeningSource> Sources,
    bool Automatic,
    string? RequestedBy,
    DateTimeOffset RequestedAt,
    DateTimeOffset CheckedAt,
    ReviewState Review,
    int? AssigneeUserId,
    string? AssigneeName,
    string? ReviewedBy,
    DateTimeOffset? ReviewedAt,
    IReadOnlyList<ScreeningActionDto> Actions
);

public sealed record ScreeningCountsDto(int Checks, int Flagged, int WaitingForReview, int CouldNotScreen);

public sealed record ScreeningProviderDto(string Name, bool IsSandbox, bool TracesFunds, IReadOnlyList<ScreeningSource> Sources);

/// <param name="Truncated">True when the fund has more checks than are sent; the counts still cover all of them.</param>
public sealed record ScreeningPageDto(ScreeningProviderDto Provider, ScreeningCountsDto Counts, bool Truncated, IReadOnlyList<ScreeningCheckDto> Checks);

/// <param name="Input">An address or a transaction hash; which, and on what chain, is told from how it is written.</param>
public sealed record ScreeningRequest(string Input);

public sealed class ScreeningRequestValidator : AbstractValidator<ScreeningRequest>
{
    public ScreeningRequestValidator()
    {
        RuleFor(x => x.Input).NotEmpty().WithMessage("Paste an address or a transaction hash.").MaximumLength(128).WithMessage(ScreeningTarget.Unreadable);
    }
}

/// <summary>What the wallet of a connection was last found to be, for the tag on the Connections page.</summary>
public sealed record WalletScreeningDto(long CheckId, ScreeningState State, ReviewState Review, string Summary, DateTimeOffset CheckedAt);

/// <summary>
/// Checks of addresses and transfers against the screening provider, and the review of what was flagged. A check
/// that the provider could not answer is kept as "could not screen" and is never counted as clear.
/// </summary>
public sealed class ScreeningService(
    IFtDbContext database,
    IScreeningProvider provider,
    AlertEvaluator evaluator,
    IFundChangeNotifier notifier,
    ICredentialVault vault,
    VenueAdapterRegistry adapters,
    TimeProvider clock,
    ILogger<ScreeningService> logger
)
{
    public const int MaxListed = 500;

    /// <summary>A wallet is checked again once its latest check is this old.</summary>
    public static readonly TimeSpan RecheckWalletsAfter = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Detail(IReadOnlyList<ScreeningFinding> Findings, IReadOnlyList<ScreeningParty> Parties, IReadOnlyList<ScreeningSource> Sources);

    /// <summary>What the provider said, or why it could not say.</summary>
    private sealed record Outcome(ScreeningAnswer? Answer, string? Error);

    // ---------------------------------------------------------------- reading

    public async Task<ScreeningPageDto?> ListAsync(int fundId, CancellationToken cancellationToken)
    {
        if (!await database.Funds.AnyAsync(f => f.Id == fundId, cancellationToken))
        {
            return null;
        }

        IQueryable<ScreeningCheck> all = database.ScreeningChecks.AsNoTracking().Where(c => c.FundId == fundId);
        ScreeningCountsDto counts = new(
            await all.CountAsync(cancellationToken),
            await all.CountAsync(c => c.State == ScreeningState.Flagged, cancellationToken),
            await all.CountAsync(c => c.State == ScreeningState.Flagged && c.Review == ReviewState.Open, cancellationToken),
            await all.CountAsync(c => c.State == ScreeningState.CouldNotScreen, cancellationToken)
        );
        // Every connected wallet's check is sent: there is one per wallet, and the screen lists the wallets from them.
        List<ScreeningCheck> checks = await all.Include(c => c.Actions).Where(c => c.Automatic && c.ConnectionId != null).ToListAsync(cancellationToken);
        // Of the rest, what waits for a decision is always sent, however many newer checks there are.
        checks.AddRange(
            await all.Include(c => c.Actions)
                .Where(c => !c.Automatic || c.ConnectionId == null)
                .OrderByDescending(c => c.State == ScreeningState.Flagged && c.Review == ReviewState.Open)
                .ThenByDescending(c => c.RequestedAt)
                .ThenByDescending(c => c.Id)
                .Take(MaxListed)
                .ToListAsync(cancellationToken)
        );
        ScreeningProviderDto about = new(provider.Name, provider.IsSandbox, provider.TracesFunds, await provider.SourcesAsync(cancellationToken));
        return new ScreeningPageDto(about, counts, counts.Checks > checks.Count, checks.OrderByDescending(c => c.RequestedAt).ThenByDescending(c => c.Id).Select(Dto).ToList());
    }

    /// <summary>The latest result for each wallet connection of a fund, by connection.</summary>
    public async Task<IReadOnlyDictionary<int, WalletScreeningDto>> WalletsAsync(int fundId, CancellationToken cancellationToken) =>
        (await database.ScreeningChecks.AsNoTracking().Where(c => c.FundId == fundId && c.Automatic && c.ConnectionId != null).ToListAsync(cancellationToken))
            .GroupBy(c => c.ConnectionId!.Value)
            .ToDictionary(g => g.Key, g => Wallet(g.OrderByDescending(c => c.Id).First()));

    private static WalletScreeningDto Wallet(ScreeningCheck check) => new(check.Id, check.State, check.Review, check.Summary, check.CheckedAt);

    // ---------------------------------------------------------------- checks

    /// <summary>Runs a check a person asked for and keeps the result, whatever it is.</summary>
    public async Task<AlertChange<ScreeningCheckDto>> CheckAsync(int fundId, string input, Actor actor, CancellationToken cancellationToken)
    {
        if (!await database.Funds.AnyAsync(f => f.Id == fundId, cancellationToken))
        {
            return AlertChange<ScreeningCheckDto>.NotFound;
        }

        if (ScreeningTarget.Detect(input) is not { } target)
        {
            return AlertChange<ScreeningCheckDto>.Refused(ScreeningTarget.Unreadable);
        }

        Outcome outcome;
        try
        {
            outcome = await RunAsync(target.Kind, target.Network, target.Reference, cancellationToken);
        }
        catch (ScreeningException e) when (e.Refused)
        {
            return AlertChange<ScreeningCheckDto>.Refused(e.Message);
        }

        DateTimeOffset now = clock.GetUtcNow();
        ScreeningCheck check = new()
        {
            FundId = fundId,
            Kind = target.Kind,
            Network = target.Network,
            Reference = target.Reference,
            Provider = provider.Name,
            Summary = string.Empty,
            RequestedBy = actor.Name,
            RequestedAt = now,
        };
        Apply(check, outcome, now, isNew: true, actor);
        database.ScreeningChecks.Add(check);
        await database.SaveChangesAsync(cancellationToken);
        await AfterChangeAsync(fundId, check.WaitsForReview, cancellationToken);
        return new AlertChange<ScreeningCheckDto>(Dto(check), null);
    }

    /// <summary>Asks the provider again about a check that exists. A flag is never lost to a provider that fails the second time.</summary>
    public Task<AlertChange<ScreeningCheckDto>> CheckAgainAsync(long checkId, Actor? actor, CancellationToken cancellationToken) => AgainAsync(checkId, actor, refusedChangesNothing: true, cancellationToken);

    /// <param name="refusedChangesNothing">
    /// What happens when the provider now refuses the question, as for a transaction no chain knows any more. A person
    /// is told and the check is left as it was. A check that must be made again is recorded as "could not screen".
    /// </param>
    private async Task<AlertChange<ScreeningCheckDto>> AgainAsync(long checkId, Actor? actor, bool refusedChangesNothing, CancellationToken cancellationToken)
    {
        ScreeningCheck? check = await database.ScreeningChecks.Include(c => c.Actions).FirstOrDefaultAsync(c => c.Id == checkId, cancellationToken);
        if (check is null)
        {
            return AlertChange<ScreeningCheckDto>.NotFound;
        }

        Outcome outcome;
        try
        {
            outcome = await RunAsync(check.Kind, check.Network, check.Reference, cancellationToken);
        }
        catch (ScreeningException e) when (e.Refused && refusedChangesNothing)
        {
            return AlertChange<ScreeningCheckDto>.Refused(e.Message);
        }
        catch (ScreeningException e) when (e.Refused)
        {
            outcome = new Outcome(null, e.Message);
        }

        bool waited = check.WaitsForReview;
        Apply(check, outcome, clock.GetUtcNow(), isNew: false, actor);
        if (!await SaveUnlessChangedAsync(cancellationToken))
        {
            return AlertChange<ScreeningCheckDto>.Refused(ChangedMeanwhile);
        }

        await AfterChangeAsync(check.FundId, check.WaitsForReview || waited, cancellationToken);
        return new AlertChange<ScreeningCheckDto>(Dto(check), null);
    }

    private const string ChangedMeanwhile = "This check was changed by someone else at the same moment. Open it again to see where it stands.";

    /// <summary>Saves, unless a check being saved was changed by someone else since it was read: then nothing is saved and the answer is false.</summary>
    private async Task<bool> SaveUnlessChangedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            database.DiscardChanges();
            return false;
        }
    }

    /// <summary>
    /// Checks the wallet a connection reads, the first time or again. Connections that are not wallets are left
    /// alone. It never throws for a provider that fails: connecting a wallet must not depend on screening working.
    /// </summary>
    public async Task ScreenConnectionAsync(int connectionId, CancellationToken cancellationToken)
    {
        try
        {
            VenueConnection? connection = await database
                .VenueConnections.AsNoTracking()
                .Include(c => c.ManagerAccount)
                .ThenInclude(m => m.Sleeve)
                .FirstOrDefaultAsync(c => c.Id == connectionId, cancellationToken);
            if (connection is null || adapters.Find(connection.Venue) is not { UsesAddress: true } || !vault.IsAvailable)
            {
                return;
            }

            if (ScreeningTarget.Detect(vault.Unprotect(connection.EncryptedCredentials).ApiKey) is not { Kind: ScreeningKind.Address } target)
            {
                return;
            }

            DateTimeOffset now = clock.GetUtcNow();
            int fundId = connection.ManagerAccount.Sleeve.FundId;
            ScreeningCheck? check = await database.ScreeningChecks.Include(c => c.Actions).Where(c => c.ConnectionId == connectionId && c.Automatic).OrderByDescending(c => c.Id).FirstOrDefaultAsync(cancellationToken);
            bool isNew = check is null;
            bool waited = check?.WaitsForReview == true;
            check ??= new ScreeningCheck
            {
                FundId = fundId,
                ConnectionId = connectionId,
                Kind = ScreeningKind.Address,
                Network = target.Network,
                Reference = target.Reference,
                Provider = provider.Name,
                Summary = string.Empty,
                Automatic = true,
                RequestedAt = now,
            };
            check.Subject = Cut($"{connection.ManagerAccount.Name} / {connection.Label}", 300);
            Outcome outcome;
            try
            {
                outcome = await RunAsync(ScreeningKind.Address, target.Network, target.Reference, cancellationToken);
            }
            catch (ScreeningException e)
            {
                outcome = new Outcome(null, e.Message);
            }

            Apply(check, outcome, now, isNew, null);
            if (isNew)
            {
                database.ScreeningChecks.Add(check);
            }

            await database.SaveChangesAsync(cancellationToken);
            await AfterChangeAsync(fundId, check.WaitsForReview || waited, cancellationToken);
        }
        catch (DbUpdateException e)
        {
            // Another process checked the same wallet at the same moment. Its result is the one kept; a wallet has one check.
            database.DiscardChanges();
            logger.LogInformation(e, "The wallet of connection {ConnectionId} was being screened elsewhere at the same moment.", connectionId);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            database.DiscardChanges();
            logger.LogError(e, "The wallet of connection {ConnectionId} could not be screened.", connectionId);
        }
    }

    /// <summary>The wallet connections whose check is missing or old, oldest first. Run by the worker.</summary>
    public async Task<List<int>> DueWalletsAsync(CancellationToken cancellationToken)
    {
        List<Venue> wallets = adapters.All.Where(a => a.UsesAddress).Select(a => a.Venue).ToList();
        DateTimeOffset due = clock.GetUtcNow() - RecheckWalletsAfter;
        var connections = await database
            .VenueConnections.AsNoTracking()
            .Where(c => wallets.Contains(c.Venue) && c.State != ConnectionState.Disabled)
            .Select(c => new { c.Id, CheckedAt = database.ScreeningChecks.Where(s => s.ConnectionId == c.Id && s.Automatic).Max(s => (DateTimeOffset?)s.CheckedAt) })
            .ToListAsync(cancellationToken);
        return connections.Where(c => c.CheckedAt is null || c.CheckedAt < due).OrderBy(c => c.CheckedAt).Select(c => c.Id).ToList();
    }

    /// <summary>
    /// Runs again every stored check that is not flagged and involves one of these addresses: an address that was
    /// clear when it was checked and has been listed since must not stay "not listed".
    /// </summary>
    /// <returns>How many checks were run again, and how many of those could not be: they must be tried again.</returns>
    public async Task<(int Again, int Failed)> RecheckNewlyListedAsync(IReadOnlyCollection<string> newKeys, CancellationToken cancellationToken)
    {
        if (newKeys.Count == 0)
        {
            return (0, 0);
        }

        HashSet<string> keys = newKeys.ToHashSet(StringComparer.Ordinal);
        var stored = await database.ScreeningChecks.AsNoTracking().Where(c => c.State != ScreeningState.Flagged).Select(c => new { c.Id, c.Kind, c.Reference, c.DetailJson }).ToListAsync(cancellationToken);
        int again = 0;
        int failed = 0;
        foreach (var check in stored)
        {
            bool involved = check.Kind == ScreeningKind.Address ? keys.Contains(SanctionedAddress.KeyOf(check.Reference)) : Read(check.DetailJson).Parties.Any(p => keys.Contains(SanctionedAddress.KeyOf(p.Address)));
            if (involved)
            {
                // One of its addresses is listed now. If it cannot be checked, it must not go on reading "not listed".
                AlertChange<ScreeningCheckDto> result = await AgainAsync(check.Id, null, refusedChangesNothing: false, cancellationToken);
                again++;
                if (result.Error is not null || result.Value?.State == ScreeningState.CouldNotScreen)
                {
                    failed++;
                }
            }
        }

        return (again, failed);
    }

    private async Task<Outcome> RunAsync(ScreeningKind kind, ScreeningNetwork network, string reference, CancellationToken cancellationToken)
    {
        try
        {
            return new Outcome(kind == ScreeningKind.Address ? await provider.ScreenAddressAsync(network, reference, cancellationToken) : await provider.ScreenTransferAsync(network, reference, cancellationToken), null);
        }
        catch (ScreeningException e) when (!e.Refused)
        {
            return new Outcome(null, e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException and not ScreeningException)
        {
            logger.LogError(e, "The screening provider failed on a {Kind} check.", kind);
            return new Outcome(null, "The screening provider failed. Nothing is known about this until the check is run again.");
        }
    }

    /// <summary>Writes an outcome onto a check, opening a review when it turns flagged and keeping a flag the provider could not confirm again.</summary>
    private void Apply(ScreeningCheck check, Outcome outcome, DateTimeOffset now, bool isNew, Actor? actor)
    {
        ScreeningState? before = isNew ? null : check.State;
        if (before == ScreeningState.Flagged && outcome.Answer is { Flagged: false } partly && partly.Sources.FirstOrDefault(s => s.AsOf is null) is { } silent)
        {
            // A flag is lifted only by an answer every source took part in: the one that is silent may be the one that named the address.
            Stands(check, now, actor, $"{StandsNote} {silent.Name}: {silent.Note}");
            return;
        }

        if (outcome.Answer is not { } answer)
        {
            if (before == ScreeningState.Flagged)
            {
                // The flag stands. That the later check failed is written down, and the check stays due.
                Stands(check, now, actor, $"{StandsNote} {outcome.Error}");
                return;
            }

            check.State = ScreeningState.CouldNotScreen;
            check.Summary = Cut(outcome.Error ?? "The provider did not answer.", 600);
            check.Risk = null;
            check.Sanctioned = false;
            // The addresses read on an earlier check are kept: they are how a later listing of one of them finds this check.
            IReadOnlyList<ScreeningParty> known = Read(check.DetailJson).Parties;
            check.DetailJson = known.Count > 0 ? JsonSerializer.Serialize(new Detail([], known, []), Json) : null;
        }
        else
        {
            check.State = answer.Flagged ? ScreeningState.Flagged : ScreeningState.Clear;
            check.Network = answer.Network;
            check.Chain = answer.Chain;
            check.Summary = Cut(answer.Summary, 600);
            check.Risk = answer.Risk;
            check.Sanctioned = answer.Sanctioned;
            check.DetailJson = JsonSerializer.Serialize(new Detail(answer.Findings, answer.Parties, answer.Sources), Json);
            if (answer.Flagged && before != ScreeningState.Flagged)
            {
                check.Review = ReviewState.Open;
                check.ReviewedBy = null;
                check.ReviewedAt = null;
            }
            else if (!answer.Flagged && check.Review == ReviewState.Open)
            {
                check.Review = ReviewState.NotNeeded;
            }
        }

        check.Provider = provider.Name;
        check.IsSandbox = provider.IsSandbox;
        check.CheckedAt = now;
        // The daily check of a wallet adds to the history only when the result changes.
        if (isNew || actor is not null)
        {
            check.Record(ScreeningActionKind.Checked, now, actor?.UserId, actor?.Name, check.Summary);
        }
        else if (before != check.State)
        {
            check.Record(ScreeningActionKind.ResultChanged, now, null, null, check.Summary);
        }
    }

    private const string StandsNote = "Could not be checked again completely; the flag stands.";

    /// <summary>Writes down that a flag was kept because the later check was not complete. The check stays due.</summary>
    private static void Stands(ScreeningCheck check, DateTimeOffset now, Actor? actor, string why)
    {
        // The worker tries again every round while a source is down. The history says so once, not every round.
        if (actor is null && check.Actions.OrderBy(a => a.At).ThenBy(a => a.Id).LastOrDefault()?.Note?.StartsWith(StandsNote, StringComparison.Ordinal) == true)
        {
            return;
        }

        check.Record(ScreeningActionKind.Checked, now, actor?.UserId, actor?.Name, Cut(why, 2000));
    }

    // ---------------------------------------------------------------- review

    public Task<AlertChange<ScreeningCheckDto>> AssignAsync(long checkId, Actor actor, Actor? assignee, CancellationToken cancellationToken) =>
        ChangeAsync(
            checkId,
            check =>
            {
                if (check.State != ScreeningState.Flagged)
                {
                    return "Only a flagged check has a review to own.";
                }

                check.AssigneeUserId = assignee?.UserId;
                check.AssigneeName = assignee?.Name;
                check.Record(ScreeningActionKind.Assigned, clock.GetUtcNow(), actor.UserId, actor.Name, assignee is null ? "Nobody" : assignee.Name);
                return null;
            },
            cancellationToken
        );

    public Task<AlertChange<ScreeningCheckDto>> CommentAsync(long checkId, Actor actor, string note, CancellationToken cancellationToken) =>
        ChangeAsync(
            checkId,
            check =>
            {
                check.Record(ScreeningActionKind.Commented, clock.GetUtcNow(), actor.UserId, actor.Name, note.Trim());
                return null;
            },
            cancellationToken
        );

    /// <summary>Records that a person looked at the flag and why it is acceptable. The reason is the record; without one nothing is cleared.</summary>
    public Task<AlertChange<ScreeningCheckDto>> ClearAsync(long checkId, Actor actor, string reason, CancellationToken cancellationToken) =>
        DecideAsync(checkId, actor, ReviewState.Cleared, ScreeningActionKind.Cleared, reason, cancellationToken);

    /// <summary>Records that a person looked at the flag and handed it on as a real concern.</summary>
    public Task<AlertChange<ScreeningCheckDto>> EscalateAsync(long checkId, Actor actor, string? note, CancellationToken cancellationToken) =>
        DecideAsync(checkId, actor, ReviewState.Escalated, ScreeningActionKind.Escalated, note, cancellationToken);

    private Task<AlertChange<ScreeningCheckDto>> DecideAsync(long checkId, Actor actor, ReviewState decision, ScreeningActionKind kind, string? note, CancellationToken cancellationToken) =>
        ChangeAsync(
            checkId,
            check =>
            {
                if (!check.WaitsForReview)
                {
                    return check.State == ScreeningState.Flagged ? $"This check has already been {(check.Review == ReviewState.Cleared ? "cleared" : "escalated")} by {check.ReviewedBy}." : "Only a flagged check is reviewed.";
                }

                DateTimeOffset now = clock.GetUtcNow();
                check.Review = decision;
                check.ReviewedBy = actor.Name;
                check.ReviewedAt = now;
                check.Record(kind, now, actor.UserId, actor.Name, string.IsNullOrWhiteSpace(note) ? null : note.Trim());
                return null;
            },
            cancellationToken,
            reviewChanged: true
        );

    private async Task<AlertChange<ScreeningCheckDto>> ChangeAsync(long checkId, Func<ScreeningCheck, string?> change, CancellationToken cancellationToken, bool reviewChanged = false)
    {
        ScreeningCheck? check = await database.ScreeningChecks.Include(c => c.Actions).FirstOrDefaultAsync(c => c.Id == checkId, cancellationToken);
        if (check is null)
        {
            return AlertChange<ScreeningCheckDto>.NotFound;
        }

        if (change(check) is { } refused)
        {
            return AlertChange<ScreeningCheckDto>.Refused(refused);
        }

        // Two people deciding the same review at the same moment: the second is told, and only one decision is recorded.
        if (!await SaveUnlessChangedAsync(cancellationToken))
        {
            return AlertChange<ScreeningCheckDto>.Refused(ChangedMeanwhile);
        }

        await AfterChangeAsync(check.FundId, reviewChanged, cancellationToken);
        return new AlertChange<ScreeningCheckDto>(Dto(check), null);
    }

    // ---------------------------------------------------------------- alerts

    /// <summary>
    /// Brings the fund's alerts in step with what now waits for review, and tells open screens. A fund gets its rule
    /// for flagged checks the first time one is flagged; an Admin who does not want the alert switches the rule off.
    /// </summary>
    private async Task AfterChangeAsync(int fundId, bool reviewMayHaveChanged, CancellationToken cancellationToken)
    {
        try
        {
            if (reviewMayHaveChanged)
            {
                // Under the fund's lock, so two checks finishing together add the rule once and not twice.
                await database.WithFundLockAsync(
                    fundId,
                    async () =>
                    {
                        if (await database.AlertRules.AnyAsync(r => r.FundId == fundId && r.Metric == AlertMetric.FlaggedChecksWaitingForReview, cancellationToken))
                        {
                            return false;
                        }

                        database.AlertRules.Add(
                            new AlertRule
                            {
                                FundId = fundId,
                                ScopeKind = AlertScopeKind.Fund,
                                ScopeId = fundId,
                                Metric = AlertMetric.FlaggedChecksWaitingForReview,
                                Operator = AlertOperator.Above,
                                Threshold = 0,
                                Severity = AlertSeverity.Critical,
                                CreatedAt = clock.GetUtcNow(),
                            }
                        );
                        await database.SaveChangesAsync(cancellationToken);
                        return true;
                    },
                    cancellationToken
                );

                await evaluator.EvaluateAsync(fundId, cancellationToken);
            }

            await notifier.NotifyAsync(fundId, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The check itself is saved. The next evaluation of the fund's alerts picks the flag up.
            database.DiscardChanges();
            logger.LogError(e, "Alerts of fund {FundId} could not be brought in step after a screening check.", fundId);
        }
    }

    // ---------------------------------------------------------------- shapes

    private static Detail Read(string? json) => json is null ? new Detail([], [], []) : JsonSerializer.Deserialize<Detail>(json, Json) ?? new Detail([], [], []);

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..length];

    private static ScreeningCheckDto Dto(ScreeningCheck check)
    {
        Detail detail = Read(check.DetailJson);
        return new ScreeningCheckDto(
            check.Id,
            check.Kind,
            check.Network,
            ScreeningTarget.NameOf(check.Network),
            check.Chain,
            check.Reference,
            check.Subject,
            check.ConnectionId,
            check.Provider,
            check.IsSandbox,
            check.State,
            check.Risk,
            check.Sanctioned,
            check.Summary,
            detail.Findings,
            detail.Parties,
            detail.Sources,
            check.Automatic,
            check.RequestedBy,
            check.RequestedAt,
            check.CheckedAt,
            check.Review,
            check.AssigneeUserId,
            check.AssigneeName,
            check.ReviewedBy,
            check.ReviewedAt,
            check.Actions.OrderBy(a => a.At).ThenBy(a => a.Id).Select(a => new ScreeningActionDto(a.Kind, a.At, a.UserName, a.Note)).ToList()
        );
    }
}
