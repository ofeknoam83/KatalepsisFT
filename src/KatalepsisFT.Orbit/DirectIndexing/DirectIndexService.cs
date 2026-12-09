using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Integration.MarketData;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.DirectIndexing;

/// <summary>One asset in the comparison of a client's index with the index it comes from.</summary>
/// <param name="IndexWeight">Weight in the index as published.</param>
/// <param name="ClientWeight">Weight in this client's version of it.</param>
/// <param name="HeldWeight">What the account holds now, as a share of its value.</param>
public sealed record DirectIndexLine(string Asset, decimal IndexWeight, decimal ClientWeight, decimal Difference, decimal HeldWeight, bool Excluded, bool ExcludedByFirm, decimal? MaxWeight);

/// <param name="Applies">False when the account does not follow an index model; nothing else is filled in then.</param>
/// <param name="ActiveShare">Half the sum of the absolute weight differences: the share of the account that differs from the index.</param>
/// <param name="TrackingError">Expected yearly tracking error against the index, from the last 90 days of daily returns; null when it could not be worked out.</param>
/// <param name="Saved">True when the figures are for the rules stored on the account, false for a what-if.</param>
public sealed record DirectIndexDto(
    bool Applies,
    string ModelName,
    string ModelCode,
    DateTime AsOf,
    IReadOnlyList<DirectIndexLine> Lines,
    int IndexHoldings,
    int ClientHoldings,
    decimal ActiveShare,
    decimal? TrackingError,
    IReadOnlyList<string> ExcludedAssets,
    IReadOnlyDictionary<string, decimal> MaxWeights,
    IReadOnlyList<string> FirmRestrictedAssets,
    decimal Band,
    bool Saved
);

public sealed record DirectIndexInput(List<string>? ExcludedAssets, Dictionary<string, decimal>? MaxWeights);

/// <summary>How saving a client's index rules ended: stored, no such account, refused as things stand (with why), or not valid (with why).</summary>
public sealed record DirectIndexSaveResult(bool Saved, bool NotFound, bool Conflict, string? Problem)
{
    public static readonly DirectIndexSaveResult Done = new(true, false, false, null);
    public static readonly DirectIndexSaveResult Missing = new(false, true, false, null);

    public static DirectIndexSaveResult Refused(string why) => new(false, false, true, why);

    public static DirectIndexSaveResult Invalid(string why) => new(false, false, false, why);
}

/// <summary>
/// Shows a client's own index next to the index it comes from, for the rules stored on the account or for rules
/// being tried out, and stores new rules. Both sides are worked out by the same engine, on the same prices.
/// </summary>
public sealed class DirectIndexService(RiaDbContext db, AccountData data, AccountEvaluator evaluator, BinancePublicClient binance, IAccountValuationService valuation)
{
    public const int MaxExclusions = 40;
    public const int TrackingWindowDays = 90;

    /// <summary>Null when the account does not exist.</summary>
    public async Task<DirectIndexDto?> GetAsync(int accountId, DirectIndexInput? whatIf, CancellationToken cancellationToken)
    {
        RiaAccount? account = await db.Accounts.AsNoTracking().Include(a => a.Wallets).Include(a => a.Firm).FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return null;
        }

        AccountModelContext? stored = await data.LoadModelAsync(account, cancellationToken);
        if (stored is null || !DirectIndex.Applies(stored.ParentDefinition))
        {
            return new DirectIndexDto(false, string.Empty, string.Empty, DateTime.UtcNow, [], 0, 0, 0m, null, [], new Dictionary<string, decimal>(), [], 0m, true);
        }

        RiaAccountRestrictions rules = whatIf is null ? stored.Restrictions : Normalise(whatIf);
        AccountModelContext client = With(AccountData.Personalised(stored.Subscription, stored.Version, stored.ParentDefinition, Parents(stored), stored.Policy, rules), asPublished: false, rebuildNow: whatIf is not null);
        // The index as published: no client rules, none of the firm's either, and no regard to what the account holds.
        AccountModelContext index = With(
            AccountData.Personalised(stored.Subscription, stored.Version, stored.ParentDefinition, Parents(stored), new RiaPolicy { MaxWeightPerAsset = 1m }, new RiaAccountRestrictions()),
            asPublished: true,
            rebuildNow: false
        );

        AccountEvaluation own = await evaluator.EvaluateAsync(account, client, ProposalKind.Rebalance, cancellationToken);
        AccountEvaluation parent = await evaluator.EvaluateAsync(account, index, ProposalKind.Rebalance, cancellationToken);

        string cash = RiaAssets.Normalize(account.CashAsset);
        Dictionary<string, decimal> clientWeights = Weights(own.Policy.Target.SpotWeights);
        Dictionary<string, decimal> indexWeights = Weights(parent.Policy.Target.SpotWeights);
        Dictionary<string, decimal> held = own
            .Valuation.Lines.Where(l => l.Instrument == "Spot")
            .GroupBy(l => RiaAssets.Normalize(l.Asset), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Weight), StringComparer.OrdinalIgnoreCase);
        HashSet<string> excluded = new(rules.ExcludedAssets.Select(RiaAssets.Normalize), StringComparer.OrdinalIgnoreCase);
        HashSet<string> byFirm = new(stored.Policy.RestrictedAssets.Select(RiaAssets.Normalize), StringComparer.OrdinalIgnoreCase);

        List<DirectIndexLine> lines = indexWeights
            .Keys.Concat(clientWeights.Keys)
            .Concat(excluded)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(a => !string.Equals(a, cash, StringComparison.OrdinalIgnoreCase) || indexWeights.GetValueOrDefault(a) > 0.0001m || clientWeights.GetValueOrDefault(a) > 0.0001m)
            .Select(a =>
            {
                decimal inIndex = indexWeights.GetValueOrDefault(a);
                decimal inClient = clientWeights.GetValueOrDefault(a);
                decimal? cap = rules.MaxWeights.Where(c => string.Equals(c.Key, a, StringComparison.OrdinalIgnoreCase)).Select(c => (decimal?)c.Value).FirstOrDefault();
                return new DirectIndexLine(a, Math.Round(inIndex, 6), Math.Round(inClient, 6), Math.Round(inClient - inIndex, 6), Math.Round(held.GetValueOrDefault(a), 6), excluded.Contains(a), byFirm.Contains(a), cap);
            })
            .OrderByDescending(l => l.IndexWeight)
            .ThenByDescending(l => l.ClientWeight)
            .ThenBy(l => l.Asset, StringComparer.Ordinal)
            .ToList();

        decimal activeShare = lines.Sum(l => Math.Abs(l.Difference)) / 2m;
        decimal? trackingError = activeShare == 0m ? 0m : await TrackingErrorAsync(lines, cash, cancellationToken);
        RiaModel? model = await db.Models.AsNoTracking().FirstOrDefaultAsync(m => m.Id == stored.Version.ModelId, cancellationToken);

        return new DirectIndexDto(
            true,
            model?.Name ?? string.Empty,
            model?.Code ?? string.Empty,
            own.Market.AsOf,
            lines,
            lines.Count(l => l.IndexWeight > 0m && !string.Equals(l.Asset, cash, StringComparison.OrdinalIgnoreCase)),
            lines.Count(l => l.ClientWeight > 0m && !string.Equals(l.Asset, cash, StringComparison.OrdinalIgnoreCase)),
            Math.Round(activeShare, 6),
            trackingError,
            rules.ExcludedAssets,
            rules.MaxWeights,
            stored.Policy.RestrictedAssets,
            stored.ParentDefinition.Rebalance.Band,
            whatIf is null
        );
    }

    /// <summary>
    /// Stores the rules on the account, writes the audit line and values the account against its new index.
    /// Proposals made under the old rules are dealt with as <see cref="RulesChange"/> says. An approval that lands
    /// while this runs wins, and nothing is changed.
    /// </summary>
    public async Task<DirectIndexSaveResult> SaveAsync(int accountId, DirectIndexInput input, int userId, CancellationToken cancellationToken)
    {
        if (Validate(input) is { } problem)
        {
            return DirectIndexSaveResult.Invalid(problem);
        }

        RiaAccount? account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return DirectIndexSaveResult.Missing;
        }

        if (account.Stage == RiaAccountStage.Closed)
        {
            return DirectIndexSaveResult.Refused("The account is closed.");
        }

        RiaAccountRestrictions rules = Normalise(input);
        RiaAccountRestrictions before = RiaJson.Deserialize<RiaAccountRestrictions>(account.RestrictionsJson);
        if (RulesChange.Same(before, rules))
        {
            return DirectIndexSaveResult.Done;
        }

        // The lock, the look at the account's proposals and the save are one transaction (see RulesChange.LockAsync).
        string rulesAsRead = account.RestrictionsJson;
        string? blocker = null;
        try
        {
            await db.InTransactionAsync(
                async () =>
                {
                    if (!await RulesChange.LockAsync(db, accountId, rulesAsRead, cancellationToken))
                    {
                        blocker = RulesChange.ChangedMeanwhile;
                        return;
                    }

                    (blocker, List<int> cancelled) = await RulesChange.PrepareAsync(db, accountId, userId, cancellationToken);
                    if (blocker is not null)
                    {
                        return;
                    }

                    rules.ChangedAt = DateTime.UtcNow;
                    account.RestrictionsJson = RiaJson.Serialize(rules);
                    RiaAudit.Add(db, "DirectIndexRulesChanged", AuditTypes.Account, account.Id, userId, new { before, after = rules, cancelledProposals = cancelled });
                    await db.SaveChangesAsync(cancellationToken);
                },
                cancellationToken
            );
        }
        catch (DbUpdateConcurrencyException)
        {
            // A waiting proposal was rejected, edited or cancelled while this ran. Nothing was written.
            db.ChangeTracker.Clear();
            return DirectIndexSaveResult.Refused(RiaConcurrency.ProposalChanged);
        }

        if (blocker is not null)
        {
            db.ChangeTracker.Clear();
            return DirectIndexSaveResult.Refused(blocker);
        }

        db.ChangeTracker.Clear();
        try
        {
            await valuation.ValueAccountAsync(accountId, cancellationToken);
        }
        catch (MarketDataUnavailableException)
        {
            // The rules are stored; the next valuation shows the drift they cause.
        }

        return DirectIndexSaveResult.Done;
    }

    public static string? Validate(DirectIndexInput input)
    {
        List<string> excluded = input.ExcludedAssets ?? [];
        if (excluded.Count > MaxExclusions)
        {
            return $"At most {MaxExclusions} assets can be excluded.";
        }

        if (input.MaxWeights is { Count: > MaxExclusions })
        {
            return $"At most {MaxExclusions} assets can have a largest weight.";
        }

        if (excluded.Concat(input.MaxWeights?.Keys ?? Enumerable.Empty<string>()).Any(a => string.IsNullOrWhiteSpace(a) || a.Trim().Length > 15 || !a.Trim().All(char.IsLetterOrDigit)))
        {
            return "An asset is named by its ticker: letters and digits, at most 15.";
        }

        if (input.MaxWeights is not null && input.MaxWeights.Values.Any(w => w <= 0m || w > 1m))
        {
            return "A largest weight is more than 0% and at most 100%.";
        }

        return null;
    }

    private static AccountModelContext With(AccountModelContext context, bool asPublished, bool rebuildNow) =>
        new()
        {
            Subscription = context.Subscription,
            Version = context.Version,
            Definition = context.Definition,
            ParentDefinition = context.ParentDefinition,
            BaseDefinitions = context.BaseDefinitions,
            Policy = context.Policy,
            Restrictions = context.Restrictions,
            AsPublished = asPublished,
            RebuildNow = rebuildNow,
        };

    private static RiaAccountRestrictions Normalise(DirectIndexInput input) =>
        new()
        {
            ExcludedAssets = (input.ExcludedAssets ?? []).Select(a => a.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList(),
            MaxWeights = (input.MaxWeights ?? [])
                .GroupBy(c => c.Key.Trim().ToUpperInvariant(), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Min(c => c.Value), StringComparer.Ordinal),
        };

    /// <summary>The base definitions as published: the stored context already holds this client's versions of them.</summary>
    private static Dictionary<string, Engine.ModelDefinition> Parents(AccountModelContext stored) =>
        stored.BaseDefinitions.ToDictionary(b => b.Key, b => b.Value, StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, decimal> Weights(IReadOnlyDictionary<string, decimal> spot) =>
        spot.Where(w => w.Value > 0m).ToDictionary(w => RiaAssets.Normalize(w.Key), w => w.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The yearly volatility of the difference between the two portfolios, from the covariance of the assets' daily
    /// returns over the last <see cref="TrackingWindowDays"/> days. Cash does not move. Null when prices are missing.
    /// </summary>
    private async Task<decimal?> TrackingErrorAsync(IReadOnlyList<DirectIndexLine> lines, string cash, CancellationToken cancellationToken)
    {
        List<DirectIndexLine> moving = lines.Where(l => l.Difference != 0m && !string.Equals(l.Asset, cash, StringComparison.OrdinalIgnoreCase)).ToList();
        if (moving.Count == 0)
        {
            return 0m;
        }

        var returns = new List<double[]>();
        try
        {
            foreach (DirectIndexLine line in moving)
            {
                DailySeries? series = await binance.GetRecentDailyAsync(line.Asset, TrackingWindowDays + 1, cancellationToken);
                if (series is null || series.Closes.Count < 30)
                {
                    return null;
                }

                double[] daily = new double[series.Closes.Count - 1];
                for (int i = 1; i < series.Closes.Count; i++)
                {
                    daily[i - 1] = series.Closes[i - 1] == 0m ? 0d : (double)(series.Closes[i] / series.Closes[i - 1] - 1m);
                }

                returns.Add(daily);
            }
        }
        catch (MarketDataUnavailableException)
        {
            return null;
        }

        int days = returns.Min(r => r.Length);
        double[] active = new double[days];
        for (int a = 0; a < moving.Count; a++)
        {
            double weight = (double)moving[a].Difference;
            double[] series = returns[a];
            int offset = series.Length - days;
            for (int d = 0; d < days; d++)
            {
                active[d] += weight * series[offset + d];
            }
        }

        double mean = active.Average();
        double variance = active.Sum(x => (x - mean) * (x - mean)) / Math.Max(1, days - 1);
        return Math.Round((decimal)Math.Sqrt(variance * 365d), 6);
    }
}
