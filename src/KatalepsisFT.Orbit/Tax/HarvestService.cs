using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KatalepsisFT.Orbit.Tax;

public sealed record HarvestLotPlan(int LotId, string Asset, DateTime AcquiredAt, decimal Quantity, decimal CostPerUnitUsd, decimal PriceUsd, decimal LossUsd, bool LongTerm);

/// <summary>What a harvest proposal sells and what that is expected to realise. Stored with the proposal.</summary>
public sealed class HarvestPlan
{
    public List<HarvestLotPlan> Lots { get; set; } = new();

    /// <summary>Positive figure.</summary>
    public decimal ExpectedLossUsd { get; set; }
    public decimal EstimatedTaxSavingUsd { get; set; }

    /// <summary>Assets sold and not bought back because the client or the firm excludes them.</summary>
    public List<string> NotBoughtBack { get; set; } = new();
    public string BuyBack { get; set; } = "At once";
}

/// <summary>
/// Written here, not copied. Builds a tax-loss harvest as a proposal: it sells the lots held at a loss and buys the
/// same assets back at once, so the account stays on its target while the loss is realised. It goes through the
/// same pre-trade checks, approval and executor as a rebalance.
///
/// Buying back at once is right while the US wash-sale rule does not cover digital assets held directly. A bill to
/// extend it was before Congress in late 2026; if it passes, the buy-back has to wait, and this is the place.
/// </summary>
public sealed class HarvestService(
    RiaDbContext db,
    AccountData data,
    AccountEvaluator evaluator,
    TaxService tax,
    IOptions<RiaPlatformOptions> options,
    TimeProvider time,
    ILogger<HarvestService> logger
)
{
    /// <summary>The buy-back is this much smaller than the sale, so the proceeds cover it after costs on both sides.</summary>
    public const decimal BuyBackHaircut = 0.003m;

    public async Task<ProposalGenerationResult> GenerateAsync(int accountId, IReadOnlyCollection<string>? onlyAssets, int userId, CancellationToken cancellationToken)
    {
        RiaAccount? account = await db.Accounts.AsNoTracking().Include(a => a.Wallets).Include(a => a.Firm).FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return Fail($"Account {accountId} not found.");
        }

        if (account.Stage == RiaAccountStage.Closed)
        {
            return Fail("The account is closed.");
        }

        if (TaxService.NotTaxableReason(account) is { } notTaxable)
        {
            return Fail(notTaxable);
        }

        AccountModelContext? model = await data.LoadModelAsync(account, cancellationToken);
        if (model is null)
        {
            return Fail("The account does not follow a model.");
        }

        if (HoldingsSource.PaperTradingBlocker(account, account.Wallets) is { } paperBlocker)
        {
            return Fail(paperBlocker);
        }

        int? openProposalId = await db
            .Proposals.AsNoTracking()
            .Where(p => p.AccountId == account.Id && (p.Status == ProposalStatus.PendingApproval || p.Status == ProposalStatus.Approved || p.Status == ProposalStatus.Executing))
            .Select(p => (int?)p.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (openProposalId is int openId)
        {
            return Fail($"Proposal {openId} for this account is still open; approve, reject or cancel it first.");
        }

        bool moduleHalted = await data.IsModuleHaltedAsync(cancellationToken);
        PreTradeCheckResult halt = PreTradeChecks.Halt(account, moduleHalted);
        if (!halt.Passed)
        {
            return new ProposalGenerationResult(false, null, halt.Detail, [halt]);
        }

        await tax.SyncFillsAsync(accountId, cancellationToken);
        db.ChangeTracker.Clear();
        AccountEvaluation evaluation = await evaluator.EvaluateAsync(account, model, ProposalKind.Rebalance, cancellationToken);
        if (evaluation.Valuation.NavUsd <= 0m || evaluation.Valuation.MissingPrices.Count > 0)
        {
            return Fail("The account could not be valued, so its lots cannot be judged.");
        }

        RiaTaxProfile profile = await tax.ProfileAsync(accountId, track: false, cancellationToken);
        RiaPlatformOptions settings = options.Value;
        DateTime now = time.GetUtcNow().UtcDateTime;
        decimal? maxOrderUsd = ExecutionCaps.MaxOrderUsd(account, account.Mode, settings);
        List<string> named = (onlyAssets ?? []).Where(a => !string.IsNullOrWhiteSpace(a)).Select(RiaAssets.Normalize).ToList();
        HashSet<string>? wanted = named.Count > 0 ? new HashSet<string>(named, StringComparer.OrdinalIgnoreCase) : null;
        HashSet<string> excluded = new(model.Policy.RestrictedAssets.Concat(model.Restrictions.ExcludedAssets).Select(RiaAssets.Normalize), StringComparer.OrdinalIgnoreCase);
        string cash = RiaAssets.Normalize(account.CashAsset);

        List<RiaTaxLot> open = await db.TaxLots.AsNoTracking().Where(l => l.AccountId == accountId && l.RemainingQuantity > 0m).ToListAsync(cancellationToken);
        Dictionary<int, RiaTaxLot> byId = open.ToDictionary(l => l.Id);
        // The same rule the tax page uses for "available to harvest", at the prices of this moment.
        List<LotView> harvestable = TaxLotLedger
            .MarkHarvestable(open.Select(l => TaxLotLedger.View(l, evaluation.Valuation.Prices.GetValueOrDefault(l.Asset), now)), profile.HarvestThresholdUsd)
            .Where(l => l.Harvestable)
            .ToList();
        var plan = new HarvestPlan();
        var sells = new List<(string Asset, decimal Quantity, decimal Price)>();
        foreach (IGrouping<string, LotView> group in harvestable.GroupBy(l => l.Asset, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            string asset = group.Key;
            if (string.Equals(asset, cash, StringComparison.OrdinalIgnoreCase) || (wanted is not null && !wanted.Contains(asset)))
            {
                continue;
            }

            decimal price = evaluation.Valuation.Prices[asset];
            decimal held = evaluation.Valuation.SpotQuantities.GetValueOrDefault(asset);
            decimal quantity = 0m;
            // Highest cost first: the order the ledger closes lots in when the sale fills. Every lot of the asset that
            // costs more than these is under water too, so what is sold is exactly the lots listed here.
            foreach (LotView view in group.OrderByDescending(l => l.CostPerUnitUsd).ThenBy(l => l.AcquiredAt).ThenBy(l => l.Id))
            {
                decimal room = held - quantity;
                if (maxOrderUsd is decimal cap)
                {
                    room = Math.Min(room, cap / price - quantity);
                }

                decimal take = Math.Min(view.Quantity, Math.Max(0m, room));
                if (take * price < 1m)
                {
                    break;
                }

                RiaTaxLot lot = byId[view.Id];
                quantity += take;
                plan.Lots.Add(new HarvestLotPlan(lot.Id, asset, lot.AcquiredAt, take, lot.CostPerUnitUsd, price, Math.Round(take * (lot.CostPerUnitUsd - price), 2), view.LongTerm));
            }

            if (quantity > 0m)
            {
                sells.Add((asset, Math.Round(quantity, 8, MidpointRounding.ToZero), price));
            }
        }

        if (sells.Count == 0)
        {
            return Fail($"No asset is at a loss of {profile.HarvestThresholdUsd:0} USD or more across its lots, so there is nothing to harvest.");
        }

        plan.ExpectedLossUsd = plan.Lots.Sum(l => l.LossUsd);
        plan.EstimatedTaxSavingUsd = Math.Round(plan.Lots.Sum(l => l.LossUsd * (l.LongTerm ? profile.LongTermRate : profile.ShortTermRate)), 2);
        plan.NotBoughtBack = sells.Where(s => excluded.Contains(s.Asset)).Select(s => s.Asset).ToList();

        int twapMinutes = Math.Max(1, model.Definition.Rebalance.TwapMinutes);
        var orders = new List<RiaProposalOrder>();
        foreach ((string asset, decimal quantity, decimal price) in sells)
        {
            orders.Add(Order(asset, cash, RiaOrderSide.Sell, quantity, price, twapMinutes));
        }

        foreach ((string asset, decimal quantity, decimal price) in sells.Where(s => !excluded.Contains(s.Asset)))
        {
            orders.Add(Order(asset, cash, RiaOrderSide.Buy, Math.Round(quantity * (1m - BuyBackHaircut), 8, MidpointRounding.ToZero), price, twapMinutes));
        }

        for (int i = 0; i < orders.Count; i++)
        {
            orders[i].Sequence = i + 1;
        }

        // The state after every order has filled, for the checks: the same assets, a little less of each, the difference in cash.
        decimal costRate = settings.PaperCostBps / 10_000m;
        decimal sold = orders.Where(o => o.Side == RiaOrderSide.Sell).Sum(o => o.NotionalUsd);
        decimal bought = orders.Where(o => o.Side == RiaOrderSide.Buy).Sum(o => o.NotionalUsd);
        decimal cost = (sold + bought) * costRate;
        var quantitiesAfter = new Dictionary<string, decimal>(evaluation.Valuation.SpotQuantities, StringComparer.OrdinalIgnoreCase);
        foreach (RiaProposalOrder order in orders)
        {
            quantitiesAfter[order.BaseAsset] = quantitiesAfter.GetValueOrDefault(order.BaseAsset) + (order.Side == RiaOrderSide.Buy ? order.Quantity : -order.Quantity);
        }

        decimal cashAfter = evaluation.Valuation.SpotQuantities.GetValueOrDefault(cash) + sold - bought - cost;
        quantitiesAfter[cash] = cashAfter;
        decimal navAfter = evaluation.Valuation.NavUsd - cost;
        Dictionary<string, decimal> weightsAfter = quantitiesAfter
            .Where(q => q.Value != 0m)
            .ToDictionary(
                q => q.Key,
                q => navAfter <= 0m ? 0m : Math.Round(q.Value * (string.Equals(q.Key, cash, StringComparison.OrdinalIgnoreCase) ? 1m : evaluation.Valuation.Prices.GetValueOrDefault(q.Key)) / navAfter, 6),
                StringComparer.OrdinalIgnoreCase
            );
        var build = new OrderBuildResult
        {
            Orders = orders,
            WeightsAfter = weightsAfter,
            SpotQuantitiesAfter = quantitiesAfter,
            PerpQuantitiesAfter = new Dictionary<string, decimal>(evaluation.Valuation.PerpQuantities, StringComparer.OrdinalIgnoreCase),
            OptionQuantitiesAfter = new Dictionary<string, decimal>(evaluation.Valuation.OptionQuantities, StringComparer.OrdinalIgnoreCase),
            CashAfterUsd = cashAfter,
            NavAfterUsd = navAfter,
            EstimatedCostUsd = cost,
        };

        List<PreTradeCheckResult> checks = PreTradeChecks.Run(
            new PreTradeCheckInput
            {
                Account = account,
                Firm = account.Firm,
                Mode = account.Mode,
                ModuleHalted = moduleHalted,
                Definition = model.Definition,
                Policy = evaluation.Policy,
                Build = build,
                Valuation = evaluation.Valuation,
                Market = evaluation.Market,
                Holdings = evaluation.Holdings,
                Wallets = evaluation.WalletsByRole,
                ExecutedTodayUsd = await data.GetExecutedTodayUsdAsync(account.Id, now, cancellationToken),
                Options = settings,
            }
        );
        // A harvest leaves the weights where they were, so the question "inside the band afterwards?" is not its to answer.
        checks.RemoveAll(c => c.Code == CheckCodes.PostTradeBand);
        checks.Add(new PreTradeCheckResult("TAX_LOTS", "Loss lots only", true, false, $"{plan.Lots.Count} lot(s) at a loss are sold, highest cost first; expected loss {plan.ExpectedLossUsd:0.00} USD."));

        bool approvable = PreTradeChecks.IsApprovable(checks);
        string? error = approvable ? null : "Blocked by pre-trade checks: " + string.Join(" ", checks.Where(c => c.Blocking && !c.Passed).Select(c => $"[{c.Code}] {c.Detail}"));
        var proposal = new RiaProposal
        {
            AccountId = account.Id,
            ModelVersionId = model.Version.Id,
            Kind = ProposalKind.TaxLossHarvest,
            Status = approvable ? ProposalStatus.PendingApproval : ProposalStatus.Rejected,
            Mode = account.Mode,
            NavUsd = Math.Round(evaluation.Valuation.NavUsd, 2),
            TargetsJson = RiaJson.Serialize(
                new ProposalTargets
                {
                    NavUsd = evaluation.Valuation.NavUsd,
                    AsOf = evaluation.Market.AsOf == default ? now : evaluation.Market.AsOf,
                    Target = evaluation.Policy.Target,
                    HoldingsBefore = evaluation.Valuation.Lines,
                    WeightsAfter = weightsAfter,
                    EstimatedCostBps = sold + bought <= 0m ? 0m : Math.Round(cost / (sold + bought) * 10_000m, 2),
                    Harvest = plan,
                    RulesChangedAt = model.Restrictions.ChangedAt,
                }
            ),
            ChecksJson = RiaJson.Serialize(checks),
            RequiredApprovals = 1,
            Error = error is { Length: > 2000 } ? error[..1999] + "…" : error,
            CreatedAt = now,
            CreatedByUserId = userId,
        };
        foreach (RiaProposalOrder order in orders)
        {
            proposal.Orders.Add(order);
        }

        db.Proposals.Add(proposal);
        await db.SaveChangesAsync(cancellationToken);
        Features.Common.RiaAudit.Add(
            db,
            "ProposalGenerated",
            Features.Common.AuditTypes.Proposal,
            proposal.Id,
            userId,
            new
            {
                accountId = account.Id,
                kind = ProposalKind.TaxLossHarvest,
                mode = account.Mode,
                status = proposal.Status,
                navUsd = proposal.NavUsd,
                orderCount = orders.Count,
                notionalUsd = sold + bought,
                expectedLossUsd = plan.ExpectedLossUsd,
                failedChecks = checks.Where(c => !c.Passed).Select(c => c.Code).ToList(),
            },
            now
        );
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("RIA: harvest proposal {ProposalId} for account {AccountId}: {Status}, {Orders} orders.", proposal.Id, account.Id, proposal.Status, orders.Count);
        return new ProposalGenerationResult(approvable, proposal.Id, error, checks);
    }

    /// <summary>The plan stored with a harvest proposal and what its sales have realised so far. Null when the proposal is not a harvest.</summary>
    public async Task<HarvestOutcomeDto?> OutcomeAsync(int proposalId, CancellationToken cancellationToken)
    {
        RiaProposal? proposal = await db.Proposals.AsNoTracking().FirstOrDefaultAsync(p => p.Id == proposalId, cancellationToken);
        if (proposal is null || proposal.Kind != ProposalKind.TaxLossHarvest)
        {
            return null;
        }

        HarvestPlan plan = RiaJson.Deserialize<ProposalTargets>(proposal.TargetsJson).Harvest ?? new HarvestPlan();
        List<RiaRealisedGain> realised = await db.RealisedGains.AsNoTracking().Where(g => g.ProposalId == proposalId).ToListAsync(cancellationToken);
        return new HarvestOutcomeDto(plan, realised.Count > 0, realised.Sum(g => g.GainUsd), realised.Where(g => !g.LongTerm).Sum(g => g.GainUsd), realised.Where(g => g.LongTerm).Sum(g => g.GainUsd));
    }

    private static RiaProposalOrder Order(string asset, string cash, RiaOrderSide side, decimal quantity, decimal price, int twapMinutes) =>
        new()
        {
            Instrument = InstrumentType.Spot,
            Symbol = $"{asset}/{cash}",
            BaseAsset = asset,
            QuoteAsset = cash,
            Side = side,
            Quantity = quantity,
            ReferencePrice = price,
            NotionalUsd = Math.Round(quantity * price, 2),
            Style = ExecutionStyle.Twap,
            TwapMinutes = twapMinutes,
            Status = RiaOrderStatus.Pending,
        };

    private static ProposalGenerationResult Fail(string error) => new(false, null, error, []);
}

/// <param name="Realised">True once sales of the proposal have been booked against lots.</param>
/// <param name="RealisedGainUsd">Negative for a loss.</param>
public sealed record HarvestOutcomeDto(HarvestPlan Plan, bool Realised, decimal RealisedGainUsd, decimal ShortTermUsd, decimal LongTermUsd);
