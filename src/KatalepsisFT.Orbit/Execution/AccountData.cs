// Copied from Katalepsis Horizen.Ria/Execution/AccountData.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>The model an account follows, with overlay base definitions resolved through RiaModels.CurrentVersionId.</summary>
public sealed class AccountModelContext
{
    public RiaSubscription Subscription { get; init; } = new();
    public RiaModelVersion Version { get; init; } = new();
    public ModelDefinition Definition { get; init; } = new();
    public IReadOnlyDictionary<string, ModelDefinition> BaseDefinitions { get; init; } = new Dictionary<string, ModelDefinition>();
    public RiaPolicy Policy { get; init; } = new();
    public RiaAccountRestrictions Restrictions { get; init; } = new();

    /// <summary>
    /// Added here: the model's definition as published. <see cref="Definition"/> is this client's own version of it
    /// when the model is an index and the client excludes assets (see DirectIndexing.DirectIndex); otherwise the two are the same.
    /// </summary>
    public ModelDefinition ParentDefinition { get; init; } = new();

    /// <summary>
    /// Added here, for comparisons only: work the index out as it is published, with no regard to what this account
    /// holds or when it last traded. (Between its monthly rebuilds an index keeps the constituents an account holds.)
    /// </summary>
    public bool AsPublished { get; init; }

    /// <summary>Added here, for trying rules out: rebuild the index now, as saving the rules would.</summary>
    public bool RebuildNow { get; init; }

    public ModelDefinition? ResolveBase(string code) => BaseDefinitions.TryGetValue(code, out ModelDefinition? d) ? d : null;
}

/// <summary>Read-only queries on the module's own tables shared by proposals, execution, valuation and the venue gateways.</summary>
public sealed class AccountData(RiaDbContext db)
{
    private const int MaxBaseDepth = 5;

    public async Task<AccountModelContext?> LoadModelAsync(RiaAccount account, CancellationToken cancellationToken)
    {
        RiaSubscription? subscription = await db
            .Subscriptions.AsNoTracking()
            .Where(s => s.AccountId == account.Id && s.EndedAt == null)
            .OrderByDescending(s => s.StartedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (subscription is null)
        {
            return null;
        }

        RiaModelVersion? version = await db.ModelVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == subscription.ModelVersionId, cancellationToken);
        if (version is null)
        {
            return null;
        }

        ModelDefinition definition = RiaJson.Deserialize<ModelDefinition>(version.DefinitionJson);
        var bases = new Dictionary<string, ModelDefinition>(StringComparer.OrdinalIgnoreCase);
        string? code = definition.BaseModelCode;
        for (int depth = 0; depth < MaxBaseDepth && !string.IsNullOrWhiteSpace(code) && !bases.ContainsKey(code); depth++)
        {
            ModelDefinition? baseDefinition = await LoadCurrentDefinitionAsync(code, cancellationToken);
            if (baseDefinition is null)
            {
                break;
            }

            bases[code] = baseDefinition;
            code = baseDefinition.BaseModelCode;
        }

        RiaFirm? firm = account.Firm ?? await db.Firms.AsNoTracking().FirstOrDefaultAsync(f => f.Id == account.FirmId, cancellationToken);
        return Personalised(
            subscription,
            version,
            definition,
            bases,
            RiaJson.Deserialize<RiaPolicy>(firm?.PolicyJson ?? "{}"),
            RiaJson.Deserialize<RiaAccountRestrictions>(account.RestrictionsJson)
        );
    }

    /// <summary>
    /// Added here. The context for one client: where the model (or the model it is built on) is an index, the assets
    /// the firm and the client exclude are taken out of the index itself, so the rest of it is reweighted.
    /// </summary>
    public static AccountModelContext Personalised(
        RiaSubscription subscription,
        RiaModelVersion version,
        ModelDefinition parent,
        IReadOnlyDictionary<string, ModelDefinition> bases,
        RiaPolicy policy,
        RiaAccountRestrictions restrictions
    )
    {
        List<string> excluded = policy.RestrictedAssets.Concat(restrictions.ExcludedAssets).ToList();
        return new AccountModelContext
        {
            Subscription = subscription,
            Version = version,
            Definition = DirectIndexing.DirectIndex.Personalise(parent, excluded),
            ParentDefinition = parent,
            BaseDefinitions = bases.ToDictionary(b => b.Key, b => DirectIndexing.DirectIndex.Personalise(b.Value, excluded), StringComparer.OrdinalIgnoreCase),
            Policy = policy,
            Restrictions = restrictions,
        };
    }

    public async Task<ModelDefinition?> LoadCurrentDefinitionAsync(string modelCode, CancellationToken cancellationToken)
    {
        RiaModel? model = await db.Models.AsNoTracking().FirstOrDefaultAsync(m => m.Code == modelCode, cancellationToken);
        if (model?.CurrentVersionId is not int versionId)
        {
            return null;
        }

        RiaModelVersion? version = await db.ModelVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId, cancellationToken);
        return version is null ? null : RiaJson.Deserialize<ModelDefinition>(version.DefinitionJson);
    }

    public Task<bool> IsModuleHaltedAsync(CancellationToken cancellationToken) =>
        db.Halts.AnyAsync(h => h.Scope == HaltScope.Module && h.ReleasedAt == null, cancellationToken);

    /// <summary>
    /// Signed perp position and average entry per asset from the module's own fills (perp orders are the module's only),
    /// optionally only those on one wallet.
    /// </summary>
    public async Task<Dictionary<string, (decimal Quantity, decimal AverageEntry)>> GetPerpLedgerAsync(
        int accountId,
        CancellationToken cancellationToken,
        int? walletId = null
    )
    {
        var fills = await db
            .Fills.AsNoTracking()
            .Where(f => f.Order!.ProposalOrder!.Proposal!.AccountId == accountId && f.Order.ProposalOrder.Instrument == InstrumentType.Perp)
            .Where(f => walletId == null || f.Order!.ProposalOrder!.WalletId == walletId)
            .Select(f => new
            {
                f.Id,
                f.TradeTime,
                f.Quantity,
                f.Price,
                f.Order!.ProposalOrder!.BaseAsset,
                f.Order.ProposalOrder.Side,
            })
            .ToListAsync(cancellationToken);

        var ledger = new Dictionary<string, (decimal Quantity, decimal AverageEntry)>(StringComparer.OrdinalIgnoreCase);
        foreach (var fill in fills.OrderBy(f => f.TradeTime).ThenBy(f => f.Id))
        {
            string asset = RiaAssets.Normalize(fill.BaseAsset);
            (decimal quantity, decimal entry) = ledger.GetValueOrDefault(asset);
            decimal signed = fill.Side == RiaOrderSide.Buy ? fill.Quantity : -fill.Quantity;
            ledger[asset] = Accumulate(quantity, entry, signed, fill.Price);
        }

        return ledger;
    }

    /// <summary>
    /// Average entry per perp asset: the paper ledger when the holdings come from it (a Paper account without wallets),
    /// the module's fills otherwise. Follows <see cref="HoldingsSource.For"/>, so a Paper account with linked wallets is
    /// valued with the entries of the venue positions it actually holds.
    /// </summary>
    public async Task<Dictionary<string, decimal>> GetPerpEntryPricesAsync(RiaAccount account, CancellationToken cancellationToken)
    {
        if (HoldingsSource.For(account, account.Wallets.ToList()) == ExecutionMode.Paper)
        {
            var rows = await db
                .PaperHoldings.AsNoTracking()
                .Where(h => h.AccountId == account.Id && h.Instrument == InstrumentType.Perp)
                .Select(h => new { h.Symbol, h.AverageCost })
                .ToListAsync(cancellationToken);
            return rows.GroupBy(r => RiaAssets.Normalize(r.Symbol)).ToDictionary(g => g.Key, g => g.First().AverageCost, StringComparer.OrdinalIgnoreCase);
        }

        Dictionary<string, (decimal Quantity, decimal AverageEntry)> ledger = await GetPerpLedgerAsync(account.Id, cancellationToken);
        return ledger.ToDictionary(x => x.Key, x => x.Value.AverageEntry, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Notional executed today (UTC) for the account: fill quantity × fill price, or × the reference (USD) price
    /// for options, whose venue prices may be quoted in the underlying.
    /// </summary>
    public async Task<decimal> GetExecutedTodayUsdAsync(int accountId, DateTime utcNow, CancellationToken cancellationToken)
    {
        DateTime start = DateTime.SpecifyKind(utcNow.Date, DateTimeKind.Utc);
        var fills = await db
            .Fills.AsNoTracking()
            .Where(f => f.TradeTime >= start && f.Order!.ProposalOrder!.Proposal!.AccountId == accountId)
            .Select(f => new
            {
                f.Quantity,
                f.Price,
                f.Order!.ProposalOrder!.Instrument,
                f.Order.ProposalOrder.ReferencePrice,
            })
            .ToListAsync(cancellationToken);
        return fills.Sum(f => f.Quantity * (f.Instrument == InstrumentType.Option ? f.ReferencePrice : f.Price));
    }

    /// <summary>
    /// Assets whose venue balances matter for an account, i.e. the assets the module manages: the assets of every model
    /// the account ever followed (current and ended subscriptions, overlay bases included), holdings that had a target
    /// weight in the latest valuation, and assets the module traded. Anything else on the wallet (an unrelated deposit)
    /// is not read on purpose: the order builder sells every held asset without a target, so reading it would make a
    /// rebalance liquidate it. A deposit that reached a snapshot has a target of 0 there and is therefore not re-read.
    /// </summary>
    public async Task<AccountAssetUniverse> GetAssetUniverseAsync(RiaAccount account, CancellationToken cancellationToken)
    {
        var universe = new AccountAssetUniverse();
        universe.Spot.Add(RiaAssets.Normalize(account.CashAsset));

        List<int> versionIds = await db
            .Subscriptions.AsNoTracking()
            .Where(s => s.AccountId == account.Id)
            .Select(s => s.ModelVersionId)
            .Distinct()
            .ToListAsync(cancellationToken);
        List<string> definitions = await db
            .ModelVersions.AsNoTracking()
            .Where(v => versionIds.Contains(v.Id))
            .Select(v => v.DefinitionJson)
            .ToListAsync(cancellationToken);
        var visitedBases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string json in definitions)
        {
            ModelDefinition? definition = TryParse(json);
            if (definition is null)
            {
                continue;
            }

            AddDefinitionAssets(universe, definition);
            string? code = definition.BaseModelCode;
            for (int depth = 0; depth < MaxBaseDepth && !string.IsNullOrWhiteSpace(code) && visitedBases.Add(code); depth++)
            {
                ModelDefinition? baseDefinition = await LoadCurrentDefinitionAsync(code, cancellationToken);
                if (baseDefinition is null)
                {
                    break;
                }

                AddDefinitionAssets(universe, baseDefinition);
                code = baseDefinition.BaseModelCode;
            }
        }

        string? holdingsJson = await db
            .PositionSnapshots.AsNoTracking()
            .Where(s => s.AccountId == account.Id)
            .OrderByDescending(s => s.AsOf)
            .Select(s => s.HoldingsJson)
            .FirstOrDefaultAsync(cancellationToken);
        if (holdingsJson is not null)
        {
            foreach (HoldingLine line in RiaJson.Deserialize<List<HoldingLine>>(holdingsJson).Where(l => l.Quantity != 0 && l.TargetWeight > 0))
            {
                AddLine(universe, line.Instrument, line.Asset, line.Symbol);
            }
        }

        var traded = await db
            .ProposalOrders.AsNoTracking()
            .Where(o => o.Proposal!.AccountId == account.Id && o.FilledQuantity != 0)
            .Select(o => new { o.Instrument, o.BaseAsset, o.Symbol })
            .Distinct()
            .ToListAsync(cancellationToken);
        foreach (var order in traded)
        {
            AddLine(universe, order.Instrument.ToString(), order.BaseAsset, order.Symbol);
        }

        return universe;
    }

    /// <summary>Spot quantities per asset in the account's latest position snapshot (empty when none).</summary>
    public async Task<Dictionary<string, decimal>> GetLastSnapshotSpotQuantitiesAsync(int accountId, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        string? holdingsJson = await db
            .PositionSnapshots.AsNoTracking()
            .Where(s => s.AccountId == accountId)
            .OrderByDescending(s => s.AsOf)
            .ThenByDescending(s => s.Id)
            .Select(s => s.HoldingsJson)
            .FirstOrDefaultAsync(cancellationToken);
        if (holdingsJson is null)
        {
            return result;
        }

        foreach (HoldingLine line in RiaJson.Deserialize<List<HoldingLine>>(holdingsJson).Where(l => l.Instrument == nameof(InstrumentType.Spot)))
        {
            string key = RiaAssets.Normalize(line.Asset);
            result[key] = result.GetValueOrDefault(key) + line.Quantity;
        }

        return result;
    }

    public static (decimal Quantity, decimal AverageEntry) Accumulate(decimal quantity, decimal entry, decimal signedFill, decimal price)
    {
        if (quantity == 0 || Math.Sign(quantity) == Math.Sign(signedFill))
        {
            decimal total = quantity + signedFill;
            decimal average = total == 0 ? 0m : (Math.Abs(quantity) * entry + Math.Abs(signedFill) * price) / Math.Abs(total);
            return (total, average);
        }

        decimal remaining = quantity + signedFill;
        if (remaining == 0)
        {
            return (0m, 0m);
        }

        // Reduced: the entry is unchanged; flipped through zero: the new side starts at the fill price.
        return Math.Sign(remaining) == Math.Sign(quantity) ? (remaining, entry) : (remaining, price);
    }

    private static void AddDefinitionAssets(AccountAssetUniverse universe, ModelDefinition definition)
    {
        string modelCash = RiaAssets.Normalize(definition.CashAsset);
        foreach (string asset in definition.Weights.Keys.Concat(definition.Universe).Concat(definition.Index?.Include ?? []))
        {
            string key = RiaAssets.Normalize(asset);
            if (key != modelCash)
            {
                universe.Spot.Add(key);
            }
        }

        foreach (string asset in definition.Perp?.Assets ?? [])
        {
            universe.Perp.Add(RiaAssets.Normalize(asset));
        }

        if (definition.Options is not null)
        {
            universe.Spot.Add(RiaAssets.Normalize(definition.Options.Underlying));
        }
    }

    private static ModelDefinition? TryParse(string json)
    {
        try
        {
            return RiaJson.Deserialize<ModelDefinition>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static void AddLine(AccountAssetUniverse universe, string instrument, string asset, string symbol)
    {
        switch (instrument)
        {
            case nameof(InstrumentType.Perp):
                universe.Perp.Add(RiaAssets.Normalize(asset));
                break;
            case nameof(InstrumentType.Option):
                universe.Options.Add(symbol.Trim().ToUpperInvariant());
                break;
            default:
                universe.Spot.Add(RiaAssets.Normalize(asset));
                break;
        }
    }
}

public sealed class AccountAssetUniverse
{
    public HashSet<string> Spot { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Perp { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Options { get; } = new(StringComparer.OrdinalIgnoreCase);
}
