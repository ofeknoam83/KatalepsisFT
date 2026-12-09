// Copied from Katalepsis Horizen.Ria/Features/Common/RiaReadModel.cs at commit 9847e4f.
using System.Linq.Expressions;
using System.Text.Json;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Integration.Wallets;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Features.Common;

/// <summary>
/// Builds the read shapes of design §3 (firm, account, model and proposal summaries/details) from RiaDbContext.
/// All queries are AsNoTracking; aggregation over decimals happens in memory (portable across MySQL and SQLite).
/// </summary>
public sealed class RiaReadModel(RiaDbContext db, IEnumerable<IModelCatalogue> catalogues, ExecutionTimings? timings = null)
{
    private readonly ExecutionTimings _timings = timings ?? new ExecutionTimings();

    public const int MaxHistoryPoints = 1000;
    public const int MaxProposalRows = 500;

    // ---------------------------------------------------------------- accounts

    public async Task<List<AccountSummary>> AccountSummariesAsync(
        Expression<Func<RiaAccount, bool>>? filter,
        CancellationToken ct
    )
    {
        IQueryable<RiaAccount> query = db.Accounts.AsNoTracking().Include(a => a.Firm);
        if (filter is not null)
        {
            query = query.Where(filter);
        }

        List<RiaAccount> accounts = await query.OrderBy(a => a.FirmId).ThenBy(a => a.Name).ToListAsync(ct);
        Dictionary<int, AccountFacts> facts = await LoadFactsAsync(accounts.Select(a => a.Id).ToList(), ct);
        return accounts.Select(a => ToSummary(a, facts[a.Id])).ToList();
    }

    public async Task<AccountDetail?> AccountDetailAsync(int accountId, CancellationToken ct)
    {
        RiaAccount? account = await db.Accounts.AsNoTracking().Include(a => a.Firm).FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null)
        {
            return null;
        }

        AccountFacts f = (await LoadFactsAsync([accountId], ct))[accountId];
        AccountSummary s = ToSummary(account, f);

        List<RiaAccountWallet> wallets = await db
            .AccountWallets.AsNoTracking()
            .Where(w => w.AccountId == accountId)
            .OrderByDescending(w => w.IsActive)
            .ThenByDescending(w => w.LinkedAt)
            .ToListAsync(ct);

        List<NavPoint> history = Downsample(
            await db
                .PositionSnapshots.AsNoTracking()
                .Where(p => p.AccountId == accountId)
                .OrderBy(p => p.AsOf)
                .ThenBy(p => p.Id)
                .Select(p => new NavPoint(p.AsOf, p.NavUsd))
                .ToListAsync(ct)
        );

        LiveSwitchState? pending = await LiveSwitchState.LoadPendingAsync(db, accountId, ct);

        return new AccountDetail
        {
            Id = s.Id,
            FirmId = s.FirmId,
            FirmName = s.FirmName,
            Name = s.Name,
            AccountType = s.AccountType,
            Stage = s.Stage,
            Mode = s.Mode,
            IsDemo = s.IsDemo,
            NavUsd = s.NavUsd,
            ModelId = s.ModelId,
            ModelCode = s.ModelCode,
            ModelName = s.ModelName,
            MaxDriftPp = s.MaxDriftPp,
            DriftStatus = s.DriftStatus,
            IsHalted = s.IsHalted,
            LastRebalanceAt = s.LastRebalanceAt,
            LiveSwitchPending = s.LiveSwitchPending,
            Custodian = account.Custodian,
            DerivativesAllowed = account.DerivativesAllowed,
            OptionsAllowed = account.OptionsAllowed,
            Restrictions = SafeDeserialize<RiaAccountRestrictions>(account.RestrictionsJson),
            CashAsset = account.CashAsset,
            MaxOrderUsd = account.MaxOrderUsd,
            MaxDailyNotionalUsd = account.MaxDailyNotionalUsd,
            Wallets = wallets.Select(ToDto).ToList(),
            Subscription = f.Subscription is null || f.Model is null
                ? null
                : new SubscriptionDto(
                    f.Subscription.Id,
                    f.Model.Id,
                    f.Model.Code,
                    f.Model.Name,
                    f.Subscription.ModelVersionId,
                    f.Version?.Version ?? 0,
                    f.Band,
                    f.Subscription.StartedAt
                ),
            Holdings = f.Lines
                .Select(l => new HoldingDto(
                    l.Asset,
                    l.Instrument,
                    l.Symbol,
                    l.Quantity,
                    l.PriceUsd,
                    l.ValueUsd,
                    l.Weight,
                    l.TargetWeight,
                    DriftRules.DriftPp(l)
                ))
                .ToList(),
            History = history,
            PendingLiveSwitch = pending?.ToDto(),
            HaltReason = f.HaltReason ?? account.HaltReason,
        };
    }

    /// <summary>Points newer than this keep every snapshot; older days keep their last snapshot only.</summary>
    public static readonly TimeSpan FullResolutionWindow = TimeSpan.FromDays(2);

    /// <summary>
    /// The worker writes a snapshot every hour, so a flat cap of the newest points would cut the history after a few weeks.
    /// Every point of the last two days is kept, older days are reduced to their last snapshot, and the result is capped at
    /// <see cref="MaxHistoryPoints"/> newest points (about three years of daily points).
    /// </summary>
    public static List<NavPoint> Downsample(List<NavPoint> ascending)
    {
        if (ascending.Count == 0)
        {
            return ascending;
        }

        DateTime cutoff = ascending[^1].AsOf - FullResolutionWindow;
        var result = new List<NavPoint>(ascending.Count);
        for (int i = 0; i < ascending.Count; i++)
        {
            NavPoint point = ascending[i];
            bool lastOfItsDay = i == ascending.Count - 1 || ascending[i + 1].AsOf.Date != point.AsOf.Date;
            if (point.AsOf >= cutoff || lastOfItsDay)
            {
                result.Add(point);
            }
        }

        return result.Count <= MaxHistoryPoints ? result : result.Skip(result.Count - MaxHistoryPoints).ToList();
    }

    public static AccountWalletDto ToDto(RiaAccountWallet w) =>
        new(w.Id, w.WalletId, w.WalletName, w.MarketCode, VenueCapabilities.MarketName(w.MarketCode), w.Role, w.IsActive, w.LinkedAt);

    private static AccountSummary ToSummary(RiaAccount a, AccountFacts f)
    {
        (decimal maxDrift, DriftStatus status) =
            f.Subscription is null ? (0m, DriftStatus.NoModel) : DriftRules.Classify(f.Lines, f.Band);
        return new AccountSummary
        {
            Id = a.Id,
            FirmId = a.FirmId,
            FirmName = a.Firm?.Name ?? string.Empty,
            Name = a.Name,
            AccountType = a.AccountType,
            Stage = a.Stage,
            Mode = a.Mode,
            IsDemo = a.IsDemo,
            NavUsd = f.Snapshot?.NavUsd ?? 0m,
            ModelId = f.Model?.Id,
            ModelCode = f.Model?.Code,
            ModelName = f.Model?.Name,
            MaxDriftPp = maxDrift,
            DriftStatus = status,
            IsHalted = a.IsHalted || f.HaltReason is not null,
            LastRebalanceAt = f.LastRebalanceAt,
            LiveSwitchPending = f.LiveSwitchPending,
        };
    }

    private sealed record ModelRef(int Id, string Code, string Name);

    private sealed record VersionRef(int Id, int Version, string DefinitionJson);

    private sealed class AccountFacts
    {
        public RiaSubscription? Subscription { get; init; }
        public ModelRef? Model { get; init; }
        public VersionRef? Version { get; init; }
        public decimal Band { get; init; }
        public RiaPositionSnapshot? Snapshot { get; init; }
        public List<HoldingLine> Lines { get; init; } = [];
        public string? HaltReason { get; init; }
        public DateTime? LastRebalanceAt { get; init; }
        public bool LiveSwitchPending { get; init; }
    }

    private async Task<Dictionary<int, AccountFacts>> LoadFactsAsync(List<int> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        List<RiaSubscription> subscriptions = await db
            .Subscriptions.AsNoTracking()
            .Where(s => ids.Contains(s.AccountId) && s.EndedAt == null)
            .ToListAsync(ct);
        Dictionary<int, RiaSubscription> subByAccount = subscriptions
            .GroupBy(s => s.AccountId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.StartedAt).ThenByDescending(s => s.Id).First());

        List<int> modelIds = subByAccount.Values.Select(s => s.ModelId).Distinct().ToList();
        List<int> versionIds = subByAccount.Values.Select(s => s.ModelVersionId).Distinct().ToList();
        Dictionary<int, ModelRef> models = await db
            .Models.AsNoTracking()
            .Where(m => modelIds.Contains(m.Id))
            .Select(m => new ModelRef(m.Id, m.Code, m.Name))
            .ToDictionaryAsync(m => m.Id, ct);
        Dictionary<int, VersionRef> versions = await db
            .ModelVersions.AsNoTracking()
            .Where(v => versionIds.Contains(v.Id))
            .Select(v => new VersionRef(v.Id, v.Version, v.DefinitionJson))
            .ToDictionaryAsync(v => v.Id, ct);
        Dictionary<int, decimal> bands = versions.ToDictionary(v => v.Key, v => ModelTraits.Parse(v.Value.DefinitionJson).Rebalance.Band);

        Dictionary<int, RiaPositionSnapshot> snapshots = await LatestSnapshotsAsync(ids, ct);

        Dictionary<int, string> halts = (
            await db
                .Halts.AsNoTracking()
                .Where(h => h.Scope == HaltScope.Account && h.ReleasedAt == null && h.AccountId != null && ids.Contains(h.AccountId.Value))
                .Select(h => new { AccountId = h.AccountId!.Value, h.Reason, h.Id })
                .ToListAsync(ct)
        )
            .GroupBy(h => h.AccountId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(h => h.Id).First().Reason);

        Dictionary<int, DateTime?> lastRebalance = (
            await db
                .Proposals.AsNoTracking()
                .Where(p =>
                    ids.Contains(p.AccountId)
                    && (p.Status == ProposalStatus.Completed || p.Status == ProposalStatus.PartiallyCompleted)
                    && p.CompletedAt != null
                )
                .Select(p => new { p.AccountId, p.CompletedAt })
                .ToListAsync(ct)
        )
            .GroupBy(p => p.AccountId)
            .ToDictionary(g => g.Key, g => g.Max(p => p.CompletedAt));

        HashSet<int> liveSwitchPending = await LiveSwitchState.PendingAccountIdsAsync(db, ids, ct);

        var result = new Dictionary<int, AccountFacts>();
        foreach (int id in ids)
        {
            subByAccount.TryGetValue(id, out RiaSubscription? sub);
            snapshots.TryGetValue(id, out RiaPositionSnapshot? snapshot);
            ModelRef? model = sub is not null && models.TryGetValue(sub.ModelId, out ModelRef? m) ? m : null;
            VersionRef? version = sub is not null && versions.TryGetValue(sub.ModelVersionId, out VersionRef? v) ? v : null;
            result[id] = new AccountFacts
            {
                Subscription = sub,
                Model = model,
                Version = version,
                Band = sub is not null && bands.TryGetValue(sub.ModelVersionId, out decimal band) ? band : new RebalancePolicy().Band,
                Snapshot = snapshot,
                Lines = snapshot is null ? [] : SafeDeserializeList<HoldingLine>(snapshot.HoldingsJson),
                HaltReason = halts.GetValueOrDefault(id),
                LastRebalanceAt = lastRebalance.GetValueOrDefault(id),
                LiveSwitchPending = liveSwitchPending.Contains(id),
            };
        }

        return result;
    }

    /// <summary>Latest snapshot per account (correlated MAX, no window functions, so it also runs on MySQL 5.7).</summary>
    public async Task<Dictionary<int, RiaPositionSnapshot>> LatestSnapshotsAsync(List<int> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        List<RiaPositionSnapshot> rows = await db
            .PositionSnapshots.AsNoTracking()
            .Where(s =>
                ids.Contains(s.AccountId)
                && s.AsOf == db.PositionSnapshots.Where(t => t.AccountId == s.AccountId).Max(t => t.AsOf)
            )
            .ToListAsync(ct);
        return rows.GroupBy(r => r.AccountId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Id).First());
    }

    // ---------------------------------------------------------------- firms

    public async Task<List<FirmSummary>> FirmSummariesAsync(CancellationToken ct)
    {
        List<RiaFirm> firms = await db.Firms.AsNoTracking().OrderBy(f => f.Name).ToListAsync(ct);
        Dictionary<int, (int Count, decimal Aum)> totals = await FirmTotalsAsync(firms.Select(f => f.Id).ToList(), ct);
        return firms.Select(f => ToSummary(f, totals.GetValueOrDefault(f.Id))).ToList();
    }

    public async Task<FirmDetail?> FirmDetailAsync(int firmId, CancellationToken ct)
    {
        RiaFirm? firm = await db.Firms.AsNoTracking().FirstOrDefaultAsync(f => f.Id == firmId, ct);
        if (firm is null)
        {
            return null;
        }

        List<AccountSummary> accounts = await AccountSummariesAsync(a => a.FirmId == firmId, ct);
        FirmSummary s = ToSummary(firm, (accounts.Count, accounts.Sum(a => a.NavUsd)));
        return new FirmDetail
        {
            Id = s.Id,
            Name = s.Name,
            Status = s.Status,
            IsDemo = s.IsDemo,
            AccountCount = s.AccountCount,
            AumUsd = s.AumUsd,
            PlatformFeeBps = s.PlatformFeeBps,
            LegalName = firm.LegalName,
            CrdNumber = firm.CrdNumber,
            ContactName = firm.ContactName,
            ContactEmail = firm.ContactEmail,
            Policy = SafeDeserialize<RiaPolicy>(firm.PolicyJson),
            Accounts = accounts,
        };
    }

    private static FirmSummary ToSummary(RiaFirm f, (int Count, decimal Aum) totals) =>
        new()
        {
            Id = f.Id,
            Name = f.Name,
            Status = f.Status,
            IsDemo = f.IsDemo,
            AccountCount = totals.Count,
            AumUsd = totals.Aum,
            PlatformFeeBps = f.PlatformFeeBps,
        };

    private async Task<Dictionary<int, (int Count, decimal Aum)>> FirmTotalsAsync(List<int> firmIds, CancellationToken ct)
    {
        var accounts = await db
            .Accounts.AsNoTracking()
            .Where(a => firmIds.Contains(a.FirmId))
            .Select(a => new { a.Id, a.FirmId })
            .ToListAsync(ct);
        Dictionary<int, RiaPositionSnapshot> snapshots = await LatestSnapshotsAsync(accounts.Select(a => a.Id).ToList(), ct);
        return accounts
            .GroupBy(a => a.FirmId)
            .ToDictionary(
                g => g.Key,
                g => (g.Count(), g.Sum(a => snapshots.TryGetValue(a.Id, out RiaPositionSnapshot? s) ? s.NavUsd : 0m))
            );
    }

    // ---------------------------------------------------------------- models

    public async Task<List<ModelSummary>> ModelSummariesAsync(ModelKind? kind, CancellationToken ct)
    {
        IQueryable<RiaModel> query = db.Models.AsNoTracking().Include(m => m.Versions);
        if (kind is not null)
        {
            query = query.Where(m => m.Kind == kind);
        }

        List<RiaModel> models = await query.OrderBy(m => m.Kind).ThenBy(m => m.Name).ToListAsync(ct);
        return await BuildModelSummariesAsync(models, ct);
    }

    public async Task<ModelDetail?> ModelDetailAsync(int modelId, CancellationToken ct)
    {
        RiaModel? model = await db.Models.AsNoTracking().Include(m => m.Versions).FirstOrDefaultAsync(m => m.Id == modelId, ct);
        if (model is null)
        {
            return null;
        }

        ModelSummary s = (await BuildModelSummariesAsync([model], ct))[0];
        List<int> versionIds = model.Versions.Select(v => v.Id).ToList();
        List<RiaApproval> approvals = await db
            .Approvals.AsNoTracking()
            .Where(a => a.Subject == ApprovalSubject.ModelVersion && versionIds.Contains(a.SubjectId))
            .OrderBy(a => a.CreatedAt)
            .ToListAsync(ct);
        List<int> followerIds = await db
            .Subscriptions.AsNoTracking()
            .Where(x => x.ModelId == modelId && x.EndedAt == null)
            .Select(x => x.AccountId)
            .ToListAsync(ct);
        List<AccountSummary> accounts = followerIds.Count == 0 ? [] : await AccountSummariesAsync(a => followerIds.Contains(a.Id), ct);

        RiaModelVersion? shown = DisplayVersion(model);
        ModelDefinition definition = ModelTraits.Parse(shown?.DefinitionJson);
        return new ModelDetail
        {
            Id = s.Id,
            Code = s.Code,
            Name = s.Name,
            Kind = s.Kind,
            Description = s.Description,
            Status = s.Status,
            CurrentVersion = s.CurrentVersion,
            AccountsFollowing = s.AccountsFollowing,
            Venues = s.Venues,
            RequiresDerivatives = s.RequiresDerivatives,
            RequiresOptions = s.RequiresOptions,
            IsSystem = s.IsSystem,
            LatestBacktest = s.LatestBacktest,
            Sparkline = s.Sparkline,
            Definition = definition,
            Requirements = await RequirementsAsync(definition, ct),
            Versions = model
                .Versions.OrderByDescending(v => v.Version)
                .Select(v => new ModelVersionDto(
                    v.Id,
                    v.Version,
                    v.Status,
                    v.ChangeNote,
                    v.DefinitionHash,
                    v.CreatedAt,
                    v.CreatedByUserId,
                    v.ApprovedAt,
                    approvals.Where(a => a.SubjectId == v.Id).Select(ApprovalRules.ToDto).ToList()
                ))
                .ToList(),
            Accounts = accounts,
        };
    }

    /// <summary>Requirements of a definition with its base models (current versions) resolved from the database.</summary>
    private async Task<ModelRequirementsDto> RequirementsAsync(ModelDefinition definition, CancellationToken ct)
    {
        var bases = new Dictionary<string, ModelDefinition>(StringComparer.OrdinalIgnoreCase);
        string? code = definition.BaseModelCode;
        while (!string.IsNullOrWhiteSpace(code) && !bases.ContainsKey(code) && bases.Count < 8)
        {
            string? json = await db
                .Models.AsNoTracking()
                .Where(m => m.Code == code && m.CurrentVersionId != null)
                .Join(db.ModelVersions, m => m.CurrentVersionId, v => v.Id, (m, v) => v.DefinitionJson)
                .FirstOrDefaultAsync(ct);
            if (json is null)
            {
                break;
            }

            ModelDefinition baseDefinition = ModelTraits.Parse(json);
            bases[code] = baseDefinition;
            code = baseDefinition.BaseModelCode;
        }

        DefinitionRequirements needs = DefinitionRequirements.For(definition, c => bases.GetValueOrDefault(c));
        var roles = new List<WalletRole> { WalletRole.Spot };
        if (definition.Perp is not null)
        {
            roles.Add(WalletRole.Perp);
        }

        if (definition.Options is not null)
        {
            roles.Add(WalletRole.Options);
        }

        return new ModelRequirementsDto(
            roles,
            needs.SpotAssets,
            needs.CashAsset,
            needs.HistoryDays,
            needs.NeedsMarketCaps,
            needs.FundingAssets,
            needs.FundingForAllSpotAssets,
            needs.OptionUnderlyings,
            needs.UnresolvedBaseModels
        );
    }

    /// <summary>The current (approved) version, else the latest one.</summary>
    public static RiaModelVersion? DisplayVersion(RiaModel model) =>
        model.Versions.FirstOrDefault(v => v.Id == model.CurrentVersionId)
        ?? model.Versions.OrderByDescending(v => v.Version).FirstOrDefault();

    private async Task<List<ModelSummary>> BuildModelSummariesAsync(List<RiaModel> models, CancellationToken ct)
    {
        List<int> modelIds = models.Select(m => m.Id).ToList();
        Dictionary<int, int> followers = (
            await db
                .Subscriptions.AsNoTracking()
                .Where(s => modelIds.Contains(s.ModelId) && s.EndedAt == null)
                .Select(s => s.ModelId)
                .ToListAsync(ct)
        )
            .GroupBy(x => x)
            .ToDictionary(g => g.Key, g => g.Count());

        Dictionary<int, int> versionToModel = models.SelectMany(m => m.Versions).ToDictionary(v => v.Id, v => v.ModelId);
        List<int> versionIds = versionToModel.Keys.ToList();
        var completed = await db
            .BacktestRuns.AsNoTracking()
            .Where(r => versionIds.Contains(r.ModelVersionId) && r.Status == BacktestStatus.Completed)
            .Select(r => new { r.Id, r.ModelVersionId, r.FinishedAt })
            .ToListAsync(ct);
        Dictionary<int, int> latestRunByModel = completed
            .GroupBy(r => versionToModel[r.ModelVersionId])
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.FinishedAt).ThenByDescending(r => r.Id).First().Id);
        List<int> runIds = latestRunByModel.Values.ToList();
        Dictionary<int, RiaBacktestRun> runs = await db
            .BacktestRuns.AsNoTracking()
            .Where(r => runIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, ct);

        Dictionary<string, CatalogueModel> catalogue = CatalogueByCode();
        var result = new List<ModelSummary>(models.Count);
        foreach (RiaModel m in models)
        {
            RiaModelVersion? current = m.Versions.FirstOrDefault(v => v.Id == m.CurrentVersionId);
            RiaModelVersion? shown = DisplayVersion(m);
            ModelDefinition definition = ModelTraits.Parse(shown?.DefinitionJson);
            catalogue.TryGetValue(m.Code, out CatalogueModel? fromCatalogue);
            RiaBacktestRun? run = latestRunByModel.TryGetValue(m.Id, out int runId) ? runs.GetValueOrDefault(runId) : null;
            var parsed = run is null ? null : BacktestResults.Parse(run.ResultJson);
            result.Add(
                new ModelSummary
                {
                    Id = m.Id,
                    Code = m.Code,
                    Name = m.Name,
                    Kind = m.Kind,
                    Description = m.Description,
                    Status = current?.Status ?? shown?.Status ?? ModelVersionStatus.Draft,
                    CurrentVersion = current?.Version,
                    AccountsFollowing = followers.GetValueOrDefault(m.Id),
                    Venues = fromCatalogue?.Venues ?? ModelTraits.Venues(definition),
                    RequiresDerivatives = ModelTraits.RequiresDerivatives(definition) || fromCatalogue?.RequiresDerivatives == true,
                    RequiresOptions = ModelTraits.RequiresOptions(definition) || fromCatalogue?.RequiresOptions == true,
                    IsSystem = m.IsSystem,
                    LatestBacktest = run is null ? null : BacktestResults.Headline(run, parsed),
                    Sparkline = BacktestResults.Sparkline(parsed),
                }
            );
        }

        return result;
    }

    private Dictionary<string, CatalogueModel> CatalogueByCode()
    {
        var map = new Dictionary<string, CatalogueModel>(StringComparer.OrdinalIgnoreCase);
        foreach (IModelCatalogue catalogue in catalogues)
        {
            foreach (CatalogueModel model in catalogue.GetModels())
            {
                map.TryAdd(model.Code, model);
            }
        }

        return map;
    }

    // ---------------------------------------------------------------- proposals

    public async Task<List<ProposalSummary>> ProposalSummariesAsync(
        ProposalStatus? status,
        int? accountId,
        CancellationToken ct
    )
    {
        IQueryable<RiaProposal> query = db.Proposals.AsNoTracking();
        if (status is not null)
        {
            query = query.Where(p => p.Status == status);
        }

        if (accountId is not null)
        {
            query = query.Where(p => p.AccountId == accountId);
        }

        List<RiaProposal> proposals = await query.OrderByDescending(p => p.Id).Take(MaxProposalRows).ToListAsync(ct);
        return await BuildProposalSummariesAsync(proposals, ct);
    }

    public async Task<ProposalDetail?> ProposalDetailAsync(int proposalId, CancellationToken ct)
    {
        RiaProposal? p = await db.Proposals.AsNoTracking().FirstOrDefaultAsync(x => x.Id == proposalId, ct);
        if (p is null)
        {
            return null;
        }

        ProposalSummary s = (await BuildProposalSummariesAsync([p], ct))[0];
        List<RiaProposalOrder> orders = await db
            .ProposalOrders.AsNoTracking()
            .Where(o => o.ProposalId == proposalId)
            .OrderBy(o => o.Sequence)
            .ToListAsync(ct);
        List<RiaApproval> approvals = await db
            .Approvals.AsNoTracking()
            .Where(a => a.Subject == ApprovalSubject.Proposal && a.SubjectId == proposalId)
            .OrderBy(a => a.CreatedAt)
            .ToListAsync(ct);
        List<RiaAuditEvent> audits = await db
            .AuditEvents.AsNoTracking()
            .Where(e => e.SubjectType == AuditTypes.Proposal && e.SubjectId == proposalId)
            .OrderBy(e => e.Id)
            .ToListAsync(ct);

        ProposalTargets targets = SafeDeserialize<ProposalTargets>(p.TargetsJson);
        return new ProposalDetail
        {
            Id = s.Id,
            AccountId = s.AccountId,
            AccountName = s.AccountName,
            FirmName = s.FirmName,
            ModelName = s.ModelName,
            Kind = s.Kind,
            Status = s.Status,
            Mode = s.Mode,
            NavUsd = s.NavUsd,
            OrderCount = s.OrderCount,
            NotionalUsd = s.NotionalUsd,
            EstimatedCostBps = s.EstimatedCostBps,
            CreatedAt = s.CreatedAt,
            CreatedByUserId = s.CreatedByUserId,
            ApprovalCount = s.ApprovalCount,
            RequiredApprovals = s.RequiredApprovals,
            Error = p.Error,
            ExecutionDefaults = new ExecutionDefaultsDto(
                (int)_timings.ChildOrderTimeout.TotalSeconds,
                _timings.MaxPriceDeviation,
                _timings.MinutesPerSlice,
                _timings.MinSliceNotionalUsd,
                _timings.MaxSlices,
                _timings.PriceOffsetBps
            ),
            Orders = orders.Select(o => ToDto(o, targets)).ToList(),
            Checks = SafeDeserializeList<PreTradeCheckResult>(p.ChecksJson),
            Approvals = approvals.Select(ApprovalRules.ToDto).ToList(),
            Timeline = Timeline(p, approvals, audits),
        };
    }

    private async Task<List<ProposalSummary>> BuildProposalSummariesAsync(List<RiaProposal> proposals, CancellationToken ct)
    {
        List<int> ids = proposals.Select(p => p.Id).ToList();
        List<int> accountIds = proposals.Select(p => p.AccountId).Distinct().ToList();
        List<int> versionIds = proposals.Select(p => p.ModelVersionId).Distinct().ToList();

        var accounts = await db
            .Accounts.AsNoTracking()
            .Where(a => accountIds.Contains(a.Id))
            .Select(a => new { a.Id, a.Name, FirmName = a.Firm!.Name })
            .ToDictionaryAsync(a => a.Id, ct);
        var modelNames = await db
            .ModelVersions.AsNoTracking()
            .Where(v => versionIds.Contains(v.Id))
            .Select(v => new { v.Id, v.Model!.Name })
            .ToDictionaryAsync(v => v.Id, v => v.Name, ct);
        var orders = await db
            .ProposalOrders.AsNoTracking()
            .Where(o => ids.Contains(o.ProposalId))
            .Select(o => new { o.ProposalId, o.NotionalUsd })
            .ToListAsync(ct);
        List<RiaApproval> approvals = await db
            .Approvals.AsNoTracking()
            .Where(a => a.Subject == ApprovalSubject.Proposal && ids.Contains(a.SubjectId))
            .ToListAsync(ct);

        return proposals
            .Select(p =>
            {
                var own = orders.Where(o => o.ProposalId == p.Id).ToList();
                ProposalTargets targets = SafeDeserialize<ProposalTargets>(p.TargetsJson);
                return new ProposalSummary
                {
                    Id = p.Id,
                    AccountId = p.AccountId,
                    AccountName = accounts.TryGetValue(p.AccountId, out var a) ? a.Name : string.Empty,
                    FirmName = a?.FirmName ?? string.Empty,
                    ModelName = modelNames.GetValueOrDefault(p.ModelVersionId),
                    Kind = p.Kind,
                    Status = p.Status,
                    Mode = p.Mode,
                    NavUsd = p.NavUsd,
                    OrderCount = own.Count,
                    NotionalUsd = own.Sum(o => o.NotionalUsd),
                    EstimatedCostBps = targets.EstimatedCostBps,
                    CreatedAt = p.CreatedAt,
                    CreatedByUserId = p.CreatedByUserId,
                    ApprovalCount = ApprovalRules.CountApprovals(approvals.Where(x => x.SubjectId == p.Id)),
                    RequiredApprovals = ApprovalRules.ForProposal(p),
                };
            })
            .ToList();
    }

    private static ProposalOrderDto ToDto(RiaProposalOrder o, ProposalTargets targets)
    {
        (decimal? before, decimal? after) = o.Instrument switch
        {
            InstrumentType.Spot => (
                targets.HoldingsBefore.Where(h => h.Instrument == "Spot" && h.Asset == o.BaseAsset).Sum(h => (decimal?)h.Weight) ?? 0m,
                targets.WeightsAfter.TryGetValue(o.BaseAsset, out decimal w) ? w : (decimal?)null
            ),
            InstrumentType.Perp => (
                targets.HoldingsBefore.Where(h => h.Instrument == "Perp" && h.Asset == o.BaseAsset).Sum(h => (decimal?)h.Weight) ?? 0m,
                targets.Target.PerpWeights.TryGetValue(o.BaseAsset, out decimal pw) ? pw : (decimal?)null
            ),
            _ => ((decimal?)null, (decimal?)null),
        };
        return new ProposalOrderDto(
            o.Id,
            o.Sequence,
            o.Instrument,
            o.MarketCode,
            VenueCapabilities.MarketName(o.MarketCode),
            o.Symbol,
            o.Side,
            o.Quantity,
            o.ReferencePrice,
            o.NotionalUsd,
            before,
            after,
            o.Status,
            o.FilledQuantity,
            o.AveragePrice,
            o.FeesUsd,
            o.OptionRight,
            o.Strike,
            o.Expiry,
            o.Error,
            new ExecutionParametersDto(
                o.Style,
                o.Pricing,
                o.LimitPrice,
                o.SliceMinQuantity,
                o.SliceMaxQuantity,
                o.TwapMinutes,
                o.WaitSecondsBetweenOrders,
                o.KeepAliveSeconds,
                o.PausePrice,
                o.MaxPauses,
                o.MaxPriceDeviation,
                o.Leverage
            )
        );
    }

    private static List<TimelineEntry> Timeline(RiaProposal p, List<RiaApproval> approvals, List<RiaAuditEvent> audits)
    {
        var entries = new List<TimelineEntry> { new(p.CreatedAt, $"Proposal generated ({p.Kind}, {p.Mode})") };
        entries.AddRange(
            approvals.Select(a => new TimelineEntry(
                a.CreatedAt,
                $"{a.Decision} by {a.UserName}{(string.IsNullOrWhiteSpace(a.Comment) ? string.Empty : $": {a.Comment}")}"
            ))
        );
        if (p.ApprovedAt is not null)
        {
            entries.Add(new TimelineEntry(p.ApprovedAt.Value, "Approved for execution"));
        }

        if (p.StartedAt is not null)
        {
            entries.Add(new TimelineEntry(p.StartedAt.Value, "Execution started"));
        }

        if (p.CompletedAt is not null)
        {
            entries.Add(new TimelineEntry(p.CompletedAt.Value, $"Execution finished: {p.Status}"));
        }

        string[] covered = ["ProposalGenerated", "ProposalApproved", "ProposalRejected", "ProposalApprovalRecorded"];
        entries.AddRange(audits.Where(e => !covered.Contains(e.Type)).Select(e => new TimelineEntry(e.CreatedAt, e.Type)));
        return entries.OrderBy(e => e.At).ToList();
    }

    // ---------------------------------------------------------------- helpers

    public static T SafeDeserialize<T>(string? json)
        where T : new()
    {
        try
        {
            return RiaJson.Deserialize<T>(json ?? string.Empty);
        }
        catch (JsonException)
        {
            return new T();
        }
        catch (NotSupportedException)
        {
            return new T();
        }
    }

    public static List<T> SafeDeserializeList<T>(string? json) => SafeDeserialize<List<T>>(json);
}
