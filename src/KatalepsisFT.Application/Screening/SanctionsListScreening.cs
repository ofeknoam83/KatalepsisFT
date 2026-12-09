using System.Globalization;
using KatalepsisFT.Domain.Screening;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KatalepsisFT.Application.Screening;

/// <param name="NewKeys">Addresses the list did not name before this load, in the form they are compared in.</param>
public sealed record ListRefresh(bool Loaded, IReadOnlyList<string> NewKeys, string? Error);

/// <summary>
/// The copy of a sanctions list kept in the database. It is loaded whole from the publisher once a day; checks are
/// made against the copy, and are refused when the copy is too old to trust.
/// </summary>
public sealed class SanctionsListStore(IFtDbContext database, ISanctionsListSource source, IServiceScopeFactory scopes, TimeProvider clock)
{
    /// <summary>The list is loaded again once the copy is this old.</summary>
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(24);

    /// <summary>A copy older than this is not checked against: the answer would be "could not screen".</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(3);

    /// <summary>After a failed load the publisher is left alone for this long, so every check does not wait on it again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    public const string LoadedElsewhere = "The list was being loaded by another process at the same moment; this load was dropped.";

    public string Name => source.Name;

    public Task<SanctionsList?> StateAsync(CancellationToken cancellationToken) => database.SanctionsLists.AsNoTracking().FirstOrDefaultAsync(l => l.Name == source.Name, cancellationToken);

    /// <summary>The list's state once it is fresh enough to check against, loading it now if it has never been loaded or has grown too old.</summary>
    public async Task<SanctionsList> EnsureUsableAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        SanctionsList? state = await StateAsync(cancellationToken);
        if (state?.LoadedAt is { } loaded && now - loaded <= MaxAge)
        {
            return state;
        }

        string? error = state?.Error;
        if (state?.AttemptedAt is not { } attempted || now - attempted > RetryAfter || state.Error is null)
        {
            error = (await RefreshAsync(cancellationToken)).Error;
            state = await StateAsync(cancellationToken);
            if (state?.LoadedAt is { } fresh && now - fresh <= MaxAge)
            {
                return state;
            }
        }

        throw new ScreeningException(
            state?.LoadedAt is { } last
                ? $"The {source.Name} list was last loaded on {last.UtcDateTime.ToString("d MMM yyyy", CultureInfo.InvariantCulture)} and could not be loaded again: {error}"
                : $"The {source.Name} list could not be loaded: {error}"
        );
    }

    /// <summary>
    /// Loads the list from its publisher and replaces the copy. A load that fails, or comes back implausibly short,
    /// changes nothing. Neither does one that another process overtook: a download that started before another
    /// load was saved may be the older file, and saving it would take away what the newer one added.
    /// It is a unit of work of its own, so nothing the caller has not saved yet is saved or dropped with it.
    /// </summary>
    public async Task<ListRefresh> RefreshAsync(CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IFtDbContext own = scope.ServiceProvider.GetRequiredService<IFtDbContext>();
        try
        {
            return await RefreshAsync(own, cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Every load and every attempt writes the list's row. It was written after this load read it.
            return new ListRefresh(false, [], LoadedElsewhere);
        }
    }

    private async Task<ListRefresh> RefreshAsync(IFtDbContext own, CancellationToken cancellationToken)
    {
        // Read before the download and held until the save: the save goes through only if nobody wrote the row in between.
        SanctionsList? state = await own.SanctionsLists.FirstOrDefaultAsync(l => l.Name == source.Name, cancellationToken);
        if (state is null)
        {
            state = new SanctionsList { Name = source.Name };
            own.SanctionsLists.Add(state);
            await own.SaveChangesAsync(cancellationToken);
        }

        DateTimeOffset now = clock.GetUtcNow();
        async Task<ListRefresh> FailedAsync(string error)
        {
            state.AttemptedAt = now;
            state.Error = error.Length > 500 ? error[..500] : error;
            await own.SaveChangesAsync(cancellationToken);
            return new ListRefresh(false, [], error);
        }

        IReadOnlyList<ListedAddress> listed;
        try
        {
            listed = await source.LoadAsync(cancellationToken);
        }
        catch (ScreeningException e)
        {
            return await FailedAsync(e.Message);
        }

        List<SanctionedAddress> existing = await own.SanctionedAddresses.Where(a => a.List == source.Name).ToListAsync(cancellationToken);
        // A publisher that suddenly names half as many addresses is far more likely to have sent a broken file than to have delisted them.
        if (listed.Count == 0 || listed.Count < existing.Count / 2)
        {
            return await FailedAsync($"The list came back with {listed.Count} addresses where {existing.Count} were expected; the copy was kept.");
        }

        now = clock.GetUtcNow();
        static string Row(string currency, int entityId, string key) => $"{entityId}|{currency}|{key}";
        Dictionary<string, SanctionedAddress> byRow = existing.ToDictionary(a => Row(a.Currency, a.EntityId, a.AddressKey));
        HashSet<string> knownKeys = existing.Select(a => a.AddressKey).ToHashSet(StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.Ordinal);
        HashSet<string> allKeys = new(StringComparer.Ordinal);
        HashSet<string> newKeys = new(StringComparer.Ordinal);
        foreach (ListedAddress address in listed)
        {
            string key = SanctionedAddress.KeyOf(address.Address);
            string row = Row(address.Currency, address.EntityId, key);
            if (!seen.Add(row))
            {
                continue;
            }

            allKeys.Add(key);

            if (byRow.TryGetValue(row, out SanctionedAddress? kept))
            {
                kept.EntityName = address.EntityName.Length > 400 ? address.EntityName[..400] : address.EntityName;
                kept.Program = address.Program is { Length: > 200 } ? address.Program[..200] : address.Program;
                continue;
            }

            own.SanctionedAddresses.Add(
                new SanctionedAddress
                {
                    List = source.Name,
                    Currency = address.Currency,
                    Address = address.Address,
                    AddressKey = key,
                    EntityName = address.EntityName.Length > 400 ? address.EntityName[..400] : address.EntityName,
                    EntityId = address.EntityId,
                    Program = address.Program is { Length: > 200 } ? address.Program[..200] : address.Program,
                    FirstSeenAt = now,
                }
            );
            if (!knownKeys.Contains(key))
            {
                newKeys.Add(key);
            }
        }

        // An address the publisher no longer names is no longer listed.
        own.SanctionedAddresses.RemoveRange(existing.Where(a => !seen.Contains(Row(a.Currency, a.EntityId, a.AddressKey))));
        state.AttemptedAt = now;
        state.LoadedAt = now;
        state.Error = null;
        state.Addresses = allKeys.Count;
        await own.SaveChangesAsync(cancellationToken);
        return new ListRefresh(true, newKeys.ToList(), null);
    }

    /// <summary>
    /// The addresses first seen since earlier checks were last matched against the list; null when there are none.
    /// They wait here until <see cref="AcknowledgeAsync"/>, whichever process loaded them and whatever happened to
    /// it afterwards.
    /// </summary>
    /// <returns>The addresses, and the time up to which they were first seen at least <paramref name="settle"/> ago: those may be acknowledged after this match.</returns>
    public async Task<(IReadOnlyList<string> Keys, DateTimeOffset? SettledThrough)?> PendingAsync(TimeSpan settle, CancellationToken cancellationToken)
    {
        DateTimeOffset? done = (await StateAsync(cancellationToken))?.RecheckedThrough;
        var pending = await database.SanctionedAddresses.AsNoTracking().Where(a => a.List == source.Name && (done == null || a.FirstSeenAt > done)).Select(a => new { a.AddressKey, a.FirstSeenAt }).ToListAsync(cancellationToken);
        if (pending.Count == 0)
        {
            return null;
        }

        DateTimeOffset settledBefore = clock.GetUtcNow() - settle;
        List<DateTimeOffset> settled = pending.Where(a => a.FirstSeenAt <= settledBefore).Select(a => a.FirstSeenAt).ToList();
        return (pending.Select(a => a.AddressKey).Distinct(StringComparer.Ordinal).ToList(), settled.Count > 0 ? settled.Max() : null);
    }

    /// <summary>Records that the earlier checks involving any address first seen up to this time have been found and marked.</summary>
    public async Task AcknowledgeAsync(DateTimeOffset through, CancellationToken cancellationToken)
    {
        // The row is also written by every load; when one gets in between, read it again and write again.
        for (int attempt = 1; ; attempt++)
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            IFtDbContext own = scope.ServiceProvider.GetRequiredService<IFtDbContext>();
            SanctionsList? state = await own.SanctionsLists.FirstOrDefaultAsync(l => l.Name == source.Name, cancellationToken);
            if (state is null || (state.RecheckedThrough is { } done && done >= through))
            {
                return;
            }

            state.RecheckedThrough = through;
            try
            {
                await own.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 5) { }
        }
    }
}

/// <summary>
/// Runs again the stored checks that involve an address listed since they were made. What is still to do is read from
/// the database every time, so it does not matter which process loaded the list or whether an earlier run was cut short.
/// </summary>
public sealed class ListChangeRescreening(SanctionsListStore lists, ScreeningService screening)
{
    /// <summary>
    /// Newly listed addresses are matched against the stored checks every round until the listing is this old, and
    /// only then count as dealt with. A check that read the list just before the listing was loaded may be saved
    /// just after a round has looked; the next round finds it.
    /// </summary>
    public static readonly TimeSpan Settle = TimeSpan.FromHours(1);

    /// <returns>How many checks were newly found to involve a listed address, how many checks were run again, and how many of those could not be and wait; null when there was nothing to do.</returns>
    public async Task<(int Found, int Again, int Failed)?> RunAsync(CancellationToken cancellationToken)
    {
        int found = 0;
        if (await lists.PendingAsync(Settle, cancellationToken) is { } pending)
        {
            // Finding the checks needs no outside system; each check then waits on its own.
            found = await screening.MarkForRescreeningAsync(pending.Keys, cancellationToken);
            if (pending.SettledThrough is { } settled)
            {
                await lists.AcknowledgeAsync(settled, cancellationToken);
            }
        }

        (int again, int failed) = await screening.RescreenDueAsync(cancellationToken);
        return found == 0 && again == 0 ? null : (found, again, failed);
    }
}

/// <summary>
/// Screening against public sanctions lists: the copy of OFAC's list, and the sanctions list kept in a contract on
/// Ethereum-type chains. It answers whether an address is itself listed. It does not trace where coins came from, so
/// "not listed" says nothing about an address that only dealt with a listed one.
/// </summary>
public sealed class SanctionsListScreening(IFtDbContext database, SanctionsListStore lists, IChainReader chain, TimeProvider clock) : IScreeningProvider
{
    public const string ProviderName = "Sanctions lists";
    public const string OnChainList = "On-chain sanctions list";

    public string Name => ProviderName;

    public bool IsSandbox => false;

    public bool TracesFunds => false;

    public async Task<IReadOnlyList<ScreeningSource>> SourcesAsync(CancellationToken cancellationToken)
    {
        SanctionsList? state = await lists.StateAsync(cancellationToken);
        string note = state switch
        {
            null or { LoadedAt: null, Error: null } => "Not loaded yet; it is loaded on the first check.",
            { LoadedAt: null } => $"Could not be loaded: {state.Error}",
            { Error: not null } => $"{state.Addresses.ToString("N0", CultureInfo.InvariantCulture)} addresses. The latest attempt to load it again failed: {state.Error}",
            _ => $"{state.Addresses.ToString("N0", CultureInfo.InvariantCulture)} addresses",
        };
        return [new ScreeningSource($"{lists.Name} list", state?.LoadedAt, note), new ScreeningSource(OnChainList, null, "Asked at the moment of each check, for addresses on Ethereum-type chains.")];
    }

    public async Task<ScreeningAnswer> ScreenAddressAsync(ScreeningNetwork network, string address, CancellationToken cancellationToken)
    {
        Looked looked = await LookAsync([address], network == ScreeningNetwork.Evm, cancellationToken);
        List<ScreeningFinding> findings = looked.Findings(address);
        string summary = findings.Count > 0 ? ListedSummary(findings) : $"Not on {looked.Covered}.";
        return new ScreeningAnswer(findings.Count > 0, findings.Count > 0 ? ScreeningRisk.Severe : null, findings.Count > 0, summary, network, null, findings, [], looked.Sources);
    }

    public async Task<ScreeningAnswer> ScreenTransferAsync(ScreeningNetwork network, string hash, CancellationToken cancellationToken)
    {
        if (network == ScreeningNetwork.Solana)
        {
            throw new ScreeningException("Transfers on Solana are not covered yet. Addresses on Solana are.", refused: true);
        }

        // The list is made usable first: there is no point reading a transfer that cannot then be checked.
        await lists.EnsureUsableAsync(cancellationToken);
        TransferParties transfer =
            await chain.ReadTransferAsync(network, hash, cancellationToken)
            ?? throw new ScreeningException(
                network == ScreeningNetwork.Evm ? "No transaction with this hash was found on Ethereum or the other chains that are read." : "No transaction with this hash was found on Bitcoin or Tron.",
                refused: true
            );
        List<string> addresses = transfer.Parties.Select(p => p.Address).ToList();
        Looked looked = await LookAsync(addresses, transfer.Network == ScreeningNetwork.Evm, cancellationToken);
        List<ScreeningFinding> findings = addresses.SelectMany(looked.Findings).ToList();
        HashSet<string> listed = findings.Select(f => SanctionedAddress.KeyOf(f.Address)).ToHashSet(StringComparer.Ordinal);
        List<ScreeningParty> parties = transfer.Parties.Select(p => new ScreeningParty(p.Address, p.Role, listed.Contains(SanctionedAddress.KeyOf(p.Address)))).ToList();
        if (findings.Count == 0 && !transfer.Complete)
        {
            // Nothing found among the addresses that were read says nothing about the ones that were not.
            throw new ScreeningException($"{transfer.Unread ?? "This transfer touches more addresses than are read."} None of the {parties.Count} addresses that were read is listed, but it cannot be screened completely.")
            {
                Parties = parties,
            };
        }

        string summary =
            findings.Count > 0
                ? $"{listed.Count} of the {parties.Count} addresses in this transfer {(listed.Count == 1 ? "is" : "are")} on a sanctions list. {ListedSummary(findings)}"
                : $"None of the {parties.Count} addresses in this transfer is on {looked.Covered}.";
        return new ScreeningAnswer(findings.Count > 0, findings.Count > 0 ? ScreeningRisk.Severe : null, findings.Count > 0, summary, transfer.Network, transfer.Chain, findings, parties, looked.Sources);
    }

    private static string ListedSummary(List<ScreeningFinding> findings)
    {
        List<string> named = findings.Where(f => f.Entity is not null).Select(f => f.Program is null ? f.Entity! : $"{f.Entity} (programme {f.Program})").Distinct(StringComparer.Ordinal).ToList();
        return named.Count > 0 ? $"Listed by OFAC: {string.Join("; ", named)}." : "Named by the on-chain sanctions list.";
    }

    /// <summary>What the sources say about a set of addresses.</summary>
    private sealed record Looked(ILookup<string, SanctionedAddress> Ofac, IReadOnlySet<string> OnChain, string ListName, string Covered, IReadOnlyList<ScreeningSource> Sources)
    {
        /// <summary>One finding per listed person or organisation; an address only the on-chain list names gets one without a name.</summary>
        public List<ScreeningFinding> Findings(string address)
        {
            List<ScreeningFinding> findings = Ofac[SanctionedAddress.KeyOf(address)]
                .GroupBy(a => a.EntityId)
                .Select(g => new ScreeningFinding("Sanctions", true, address, g.First().EntityName, $"{ListName} list", g.First().Program))
                .ToList();
            if (findings.Count == 0 && OnChain.Contains(address.ToLowerInvariant()))
            {
                findings.Add(new ScreeningFinding("Sanctions", true, address, null, OnChainList, null));
            }

            return findings;
        }
    }

    private async Task<Looked> LookAsync(IReadOnlyList<string> addresses, bool askOnChain, CancellationToken cancellationToken)
    {
        SanctionsList state = await lists.EnsureUsableAsync(cancellationToken);
        List<string> keys = addresses.Select(SanctionedAddress.KeyOf).Distinct(StringComparer.Ordinal).ToList();
        List<SanctionedAddress> matches = await database.SanctionedAddresses.AsNoTracking().Where(a => a.List == lists.Name && keys.Contains(a.AddressKey)).ToListAsync(cancellationToken);
        List<ScreeningSource> sources = [new ScreeningSource($"{lists.Name} list", state.LoadedAt, $"{state.Addresses.ToString("N0", CultureInfo.InvariantCulture)} addresses")];
        IReadOnlySet<string> onChain = new HashSet<string>();
        string covered = $"OFAC's {ShortName(lists.Name)} list";
        if (askOnChain)
        {
            // The contract repeats what OFAC lists for these chains. OFAC's own list has already been checked, so
            // when the contract cannot be asked the answer stands and says which source is missing.
            try
            {
                OnChainListAnswer answer = await chain.AskSanctionsListAsync(addresses, cancellationToken);
                onChain = answer.Listed;
                sources.Add(new ScreeningSource($"{OnChainList} ({answer.Chain})", clock.GetUtcNow(), null));
                covered += " or the on-chain sanctions list";
            }
            catch (ScreeningException e)
            {
                sources.Add(new ScreeningSource(OnChainList, null, $"Could not be asked this time: {e.Message}"));
                covered += " (the on-chain sanctions list could not be asked this time)";
            }
        }

        return new Looked(matches.ToLookup(a => a.AddressKey, StringComparer.Ordinal), onChain, lists.Name, covered, sources);
    }

    private static string ShortName(string list) => list.StartsWith("OFAC ", StringComparison.Ordinal) ? list[5..] : list;
}
