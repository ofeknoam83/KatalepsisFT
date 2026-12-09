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
/// <param name="Checks">How many checks were removed.</param>
public sealed record ScreeningRemovedDto(int Checks);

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
    /// <param name="Parties">The addresses read before the provider found it could not answer completely.</param>
    private sealed record Outcome(ScreeningAnswer? Answer, string? Error, IReadOnlyList<ScreeningParty>? Parties = null);

    /// <summary>A check that must be run again because of a new listing is tried for this long. After that it stays as it is on the screen, "could not screen" unless it was flagged already.</summary>
    public static readonly TimeSpan RescreenFor = TimeSpan.FromDays(3);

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
    public async Task<AlertChange<ScreeningCheckDto>> CheckAgainAsync(long checkId, Actor? actor, CancellationToken cancellationToken) => (await AgainAsync(checkId, actor, rescreening: false, cancellationToken)).Result;

    /// <param name="rescreening">
    /// True when the check is run again because an address it involves has been listed since. Then a question the
    /// provider now refuses, as for a transaction no chain knows any more, is recorded as "could not screen" and not
    /// left as it was, and the check stops waiting once it is done or has been tried for long enough.
    /// </param>
    /// <returns>The check as it now stands, and whether the provider answered completely this time.</returns>
    private async Task<(AlertChange<ScreeningCheckDto> Result, bool Complete)> AgainAsync(long checkId, Actor? actor, bool rescreening, CancellationToken cancellationToken)
    {
        ScreeningCheck? check = await database.ScreeningChecks.Include(c => c.Actions).FirstOrDefaultAsync(c => c.Id == checkId, cancellationToken);
        if (check is null)
        {
            return (AlertChange<ScreeningCheckDto>.NotFound, true);
        }

        Outcome outcome;
        try
        {
            outcome = await RunAsync(check.Kind, check.Network, check.Reference, cancellationToken);
        }
        catch (ScreeningException e) when (e.Refused && !rescreening)
        {
            return (AlertChange<ScreeningCheckDto>.Refused(e.Message), false);
        }
        catch (ScreeningException e) when (e.Refused)
        {
            outcome = new Outcome(null, e.Message, e.Parties);
        }

        bool waited = check.WaitsForReview;
        DateTimeOffset now = clock.GetUtcNow();
        bool complete = Apply(check, outcome, now, isNew: false, actor);
        if (check.RescreenSince is { } since && (complete || (rescreening && now - since > RescreenFor)))
        {
            check.RescreenSince = null;
        }

        if (!await SaveUnlessChangedAsync(cancellationToken))
        {
            return (AlertChange<ScreeningCheckDto>.Refused(ChangedMeanwhile), false);
        }

        await AfterChangeAsync(check.FundId, check.WaitsForReview || waited, cancellationToken);
        return (new AlertChange<ScreeningCheckDto>(Dto(check), null), complete);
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

            if (Apply(check, outcome, now, isNew, null))
            {
                check.RescreenSince = null;
            }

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
    /// Marks every stored check that involves one of these addresses, and does not yet name who listed it, as due to
    /// be run again: an address that was clear when it was checked and has been listed since must not stay "not
    /// listed", and a transfer flagged for one party must show the second. It asks no outside system, so it cannot
    /// fail for want of one, and it can be repeated for the same addresses.
    /// </summary>
    /// <returns>How many checks were marked.</returns>
    public async Task<int> MarkForRescreeningAsync(IReadOnlyCollection<string> newKeys, CancellationToken cancellationToken)
    {
        if (newKeys.Count == 0)
        {
            return 0;
        }

        HashSet<string> keys = newKeys.ToHashSet(StringComparer.Ordinal);
        var stored = await database.ScreeningChecks.AsNoTracking().Where(c => c.RescreenSince == null).Select(c => new { c.Id, c.Kind, c.Reference, c.DetailJson }).ToListAsync(cancellationToken);
        // A check that already names who listed the address has been run since the listing. Leaving those out is what
        // lets the same addresses be put to this method again, to catch a check that was saved late.
        bool Waits(ScreeningKind kind, string reference, string? json)
        {
            Detail detail = Read(json);
            HashSet<string> named = detail.Findings.Where(f => f.Entity is not null).Select(f => SanctionedAddress.KeyOf(f.Address)).ToHashSet(StringComparer.Ordinal);
            IEnumerable<string> addresses = kind == ScreeningKind.Address ? [reference] : detail.Parties.Select(p => p.Address);
            return addresses.Select(SanctionedAddress.KeyOf).Any(key => keys.Contains(key) && !named.Contains(key));
        }

        List<long> involved = stored.Where(c => Waits(c.Kind, c.Reference, c.DetailJson)).Select(c => c.Id).ToList();
        DateTimeOffset now = clock.GetUtcNow();
        foreach (long[] some in involved.Chunk(200))
        {
            foreach (ScreeningCheck check in await database.ScreeningChecks.Where(c => some.Contains(c.Id)).ToListAsync(cancellationToken))
            {
                check.RescreenSince ??= now;
            }

            // A check someone changed at the same moment is not marked by this save. Nothing is acknowledged then, and the next round marks it.
            await database.SaveChangesAsync(cancellationToken);
        }

        return involved.Count;
    }

    /// <summary>Runs again every check marked as due. One that cannot be run stays marked, for up to <see cref="RescreenFor"/> from when it was marked.</summary>
    /// <returns>How many checks were run again, and how many of those could not be.</returns>
    public async Task<(int Again, int Failed)> RescreenDueAsync(CancellationToken cancellationToken)
    {
        List<long> due = await database.ScreeningChecks.AsNoTracking().Where(c => c.RescreenSince != null).OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(cancellationToken);
        int failed = 0;
        foreach (long checkId in due)
        {
            if (!(await AgainAsync(checkId, null, rescreening: true, cancellationToken)).Complete)
            {
                failed++;
            }
        }

        return (due.Count, failed);
    }

    private async Task<Outcome> RunAsync(ScreeningKind kind, ScreeningNetwork network, string reference, CancellationToken cancellationToken)
    {
        try
        {
            return new Outcome(kind == ScreeningKind.Address ? await provider.ScreenAddressAsync(network, reference, cancellationToken) : await provider.ScreenTransferAsync(network, reference, cancellationToken), null);
        }
        catch (ScreeningException e) when (!e.Refused)
        {
            return new Outcome(null, e.Message, e.Parties);
        }
        catch (Exception e) when (e is not OperationCanceledException and not ScreeningException)
        {
            logger.LogError(e, "The screening provider failed on a {Kind} check.", kind);
            return new Outcome(null, "The screening provider failed. Nothing is known about this until the check is run again.");
        }
    }

    /// <summary>
    /// Writes an outcome onto a check, opening a review when it turns flagged, opening it again when a flagged check
    /// gains a finding nobody has decided about, and keeping a flag the provider could not confirm again.
    /// </summary>
    /// <returns>True when the provider answered completely and the answer was written; false when it could not, whatever was kept.</returns>
    private bool Apply(ScreeningCheck check, Outcome outcome, DateTimeOffset now, bool isNew, Actor? actor)
    {
        ScreeningState? before = isNew ? null : check.State;
        bool reopened = false;
        if (before == ScreeningState.Flagged && outcome.Answer is { Flagged: false } partly && partly.Sources.FirstOrDefault(s => s.AsOf is null) is { } silent)
        {
            // A flag is lifted only by an answer every source took part in: the one that is silent may be the one that named the address.
            Stands(check, now, actor, $"{StandsNote} {silent.Name}: {silent.Note}");
            return false;
        }

        if (outcome.Answer is not { } answer)
        {
            if (before == ScreeningState.Flagged)
            {
                // The flag stands. That the later check failed is written down, and the check stays due.
                Stands(check, now, actor, $"{StandsNote} {outcome.Error}");
                return false;
            }

            check.State = ScreeningState.CouldNotScreen;
            check.Summary = Cut(outcome.Error ?? "The provider did not answer.", 600);
            check.Risk = null;
            check.Sanctioned = false;
            // The addresses that were read, this time or on an earlier check, are kept: they are how a later listing of one of them finds this check.
            IReadOnlyList<ScreeningParty> known = outcome.Parties is { Count: > 0 } read ? read : Read(check.DetailJson).Parties;
            check.DetailJson = known.Count > 0 ? JsonSerializer.Serialize(new Detail([], known, []), Json) : null;
        }
        else
        {
            static string Found(ScreeningFinding finding) => $"{SanctionedAddress.KeyOf(finding.Address)}|{finding.Entity}";
            IReadOnlyList<ScreeningFinding> earlier = before == ScreeningState.Flagged ? Read(check.DetailJson).Findings : [];
            HashSet<string> decidedAbout = earlier.Select(Found).ToHashSet(StringComparer.Ordinal);
            IReadOnlyList<ScreeningFinding> findings = answer.Findings;
            IReadOnlyList<ScreeningParty> parties = answer.Parties;
            string summary = answer.Summary;
            // What a source found earlier is taken away only by an answer that source took part in. While it is silent
            // its findings stay, or the check would lose them now and show them as new when the source is back.
            HashSet<string> silentSources = answer.Sources.Where(s => s.AsOf is null).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            HashSet<string> foundNow = answer.Findings.Select(f => SanctionedAddress.KeyOf(f.Address)).ToHashSet(StringComparer.Ordinal);
            List<ScreeningFinding> kept = earlier.Where(f => silentSources.Contains(f.Source) && !foundNow.Contains(SanctionedAddress.KeyOf(f.Address))).ToList();
            if (answer.Flagged && kept.Count > 0)
            {
                HashSet<string> keptAddresses = kept.Select(f => SanctionedAddress.KeyOf(f.Address)).ToHashSet(StringComparer.Ordinal);
                findings = [.. answer.Findings, .. kept];
                parties = answer.Parties.Select(p => keptAddresses.Contains(SanctionedAddress.KeyOf(p.Address)) ? p with { Listed = true } : p).ToList();
                summary = $"{answer.Summary} {(kept.Count == 1 ? "An earlier finding is" : $"{kept.Count} earlier findings are")} kept: {string.Join(", ", kept.Select(f => f.Source).Distinct(StringComparer.Ordinal))} could not be asked this time.";
            }

            check.State = answer.Flagged ? ScreeningState.Flagged : ScreeningState.Clear;
            check.Network = answer.Network;
            check.Chain = answer.Chain;
            check.Summary = Cut(summary, 600);
            check.Risk = answer.Risk;
            check.Sanctioned = answer.Sanctioned;
            check.DetailJson = JsonSerializer.Serialize(new Detail(findings, parties, answer.Sources), Json);
            // A decision covers what was found when it was made. A party listed since is a finding nobody has decided about.
            reopened = answer.Flagged && before == ScreeningState.Flagged && check.Review is ReviewState.Cleared or ReviewState.Escalated && answer.Findings.Any(f => !decidedAbout.Contains(Found(f)));
            if (answer.Flagged && (before != ScreeningState.Flagged || reopened))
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
        else if (before != check.State || reopened)
        {
            check.Record(ScreeningActionKind.ResultChanged, now, null, null, check.Summary);
        }

        return outcome.Answer is not null;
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

    // ---------------------------------------------------------------- removing

    /// <summary>
    /// Removes the checks of a fund that people asked for, with their history, and the alerts that flagged checks
    /// raised, so that checks made to try the screen out do not stay on it. The check of every connected wallet is
    /// kept: it says how that wallet stands today, and the fund's alert is raised again at once if one of them waits
    /// for review. The fund's rules are kept too.
    /// </summary>
    /// <returns>How many checks were removed; an error when one of them was being changed at the same moment; not found for a fund that does not exist.</returns>
    public async Task<AlertChange<ScreeningRemovedDto>> RemoveAskedForAsync(int fundId, CancellationToken cancellationToken)
    {
        if (!await database.Funds.AnyAsync(f => f.Id == fundId, cancellationToken))
        {
            return AlertChange<ScreeningRemovedDto>.NotFound;
        }

        // Everything but the checks of connected wallets: what people asked for, and what is left of wallets no longer connected.
        List<ScreeningCheck> checks = await database.ScreeningChecks.Where(c => c.FundId == fundId && (!c.Automatic || c.ConnectionId == null)).ToListAsync(cancellationToken);
        List<Alert> alerts = await database.Alerts.Where(a => a.Rule.FundId == fundId && a.Rule.Metric == AlertMetric.FlaggedChecksWaitingForReview).ToListAsync(cancellationToken);
        database.ScreeningChecks.RemoveRange(checks);
        database.Alerts.RemoveRange(alerts);
        if (!await SaveUnlessChangedAsync(cancellationToken))
        {
            return AlertChange<ScreeningRemovedDto>.Refused("One of these checks was being changed at the same moment, so nothing was removed. Try again.");
        }

        // With its alerts gone, a fund whose wallet still waits for review gets its alert back from this.
        await AfterChangeAsync(fundId, reviewMayHaveChanged: alerts.Count > 0, cancellationToken);
        return new AlertChange<ScreeningRemovedDto>(new ScreeningRemovedDto(checks.Count), null);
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
