// Copied from Katalepsis Horizen.Ria/Demo/DemoSeeder.cs at commit 9847e4f.
using System.Globalization;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Demo;

/// <summary>
/// Seeds (idempotently and deterministically) three fictional RIAs with ~18 Paper SMAs, ~18 months of weekly snapshots,
/// paper holdings, historical proposals with fills and one pending proposal per firm. Every firm and account is IsDemo.
/// <see cref="DeleteAsync"/> removes demo firms and accounts with all their rows, and nothing else.
/// </summary>
// Changed from Katalepsis: given a market source the history stands on real prices, and given a settlement the
// seeded accounts are then brought in line with the live engine (see DemoMarketSource and DemoSettlement).
public sealed class DemoSeeder(
    RiaDbContext db,
    CatalogueSync catalogueSync,
    DemoMarketSource? marketSource = null,
    DemoSettlement? settlement = null,
    Integration.MarketData.BinancePublicClient? binance = null
)
{
    public const string SnapshotSource = "Demo";
    public const decimal PaperCostBps = 10m;
    public const decimal MinOrderUsd = 100m;

    private sealed record ModelInfo(int ModelId, int VersionId, string Code, ModelDefinition Definition);

    private sealed record WeekState(int Week, DateTime AsOf, decimal NavUsd, DemoTarget? Target, List<HoldingLine> Lines);

    public async Task<DemoResultDto> SeedAsync(DateTime asOfUtc, int userId, CancellationToken ct)
    {
        await catalogueSync.SyncAsync(userId, ct);
        Dictionary<string, ModelInfo> models = await LoadModelsAsync(ct);

        DateTime end = DateTime.SpecifyKind(asOfUtc.Date, DateTimeKind.Utc);
        DateTime[] dates = Enumerable.Range(0, DemoData.Weeks).Select(t => end.AddDays(-7 * (DemoData.Weeks - 1 - t))).ToArray();

        // A demo firm is recognised by its name or its CRD number, so a renamed one is not seeded a second time (its
        // "RIA-DEMO-{firm}-…" client order ids are unique and would collide).
        var existing = await db.Firms.AsNoTracking().Where(f => f.IsDemo).Select(f => new { f.Name, f.CrdNumber }).ToListAsync(ct);
        // Real prices are read only when there is something to seed: a run that finds every firm in place asks nobody anything.
        bool anythingToSeed = DemoData.Firms.Any(spec => !existing.Any(e => string.Equals(e.Name, spec.Name, StringComparison.OrdinalIgnoreCase) || e.CrdNumber == spec.CrdNumber));
        var market = new DemoMarket(DemoData.Weeks, marketSource is null || !anythingToSeed ? null : await marketSource.LoadAsync(dates, ct));
        if (anythingToSeed && marketSource is not null && !market.IsReal)
        {
            // In this system the example accounts are valued and traded at real prices. Seeding them on invented ones
            // would leave a book that falls apart at its first valuation, so nothing is seeded now; the next run tries again.
            throw new DemoDataUnavailableException("Real prices could not be read, so the example data was not loaded. Try again in a few minutes.");
        }

        if (anythingToSeed && market.IsReal)
        {
            // An asset that an index might pick can be left out when its prices cannot be read. An asset a portfolio
            // holds by its definition (a fixed weight, a rule's universe, a hedge) cannot: the market would give it an
            // invented path, the holding would be sized at an invented price, and its first real valuation would
            // move the account's value for no reason. So all of those must be real, or nothing is seeded.
            List<string> missing = DemoData
                .Firms.SelectMany(f => f.Accounts)
                .Where(a => a.ModelCode is not null && models.ContainsKey(a.ModelCode))
                .SelectMany(a => DefinitionRequirements.For(models[a.ModelCode!].Definition, code => models.TryGetValue(code, out ModelInfo? known) ? known.Definition : null).SpotAssets)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(asset => !market.HasRealPrices(asset))
                .OrderBy(asset => asset, StringComparer.Ordinal)
                .ToList();
            if (missing.Count > 0)
            {
                throw new DemoDataUnavailableException($"Real prices for {string.Join(", ", missing)} could not be read, so the example data was not loaded. Try again in a few minutes.");
            }
        }

        var seeded = new List<string>();
        await db.InTransactionAsync(
            async () =>
            {
                for (int f = 0; f < DemoData.Firms.Count; f++)
                {
                    DemoFirmSpec spec = DemoData.Firms[f];
                    if (existing.Any(e => string.Equals(e.Name, spec.Name, StringComparison.OrdinalIgnoreCase) || e.CrdNumber == spec.CrdNumber))
                    {
                        continue;
                    }

                    await SeedFirmAsync(f, spec, models, market, dates, userId, ct);
                    seeded.Add(spec.Name);
                }

                if (seeded.Count > 0)
                {
                    RiaAudit.Add(db, "DemoSeeded", AuditTypes.Demo, 0, userId, new { firms = seeded, asOf = end });
                    await db.SaveChangesAsync(ct);
                }
            },
            ct
        );

        if (settlement is not null)
        {
            // Each of these steps skips what is already done, so a run that was cut short after the firms were
            // committed is finished by the next one: accounts never valued are settled, accounts without lots get them.
            List<string> demoFirms = await db.Firms.AsNoTracking().Where(f => f.IsDemo).Select(f => f.Name).ToListAsync(ct);
            await settlement.RunAsync(demoFirms, ct);
            if (binance is not null)
            {
                await settlement.SeedTaxLotsAsync(demoFirms, binance, ct);
            }

            await settlement.QueueBacktestsAsync(ct);
        }

        return new DemoResultDto(
            await db.Firms.CountAsync(x => x.IsDemo, ct),
            await db.Accounts.CountAsync(x => x.IsDemo, ct),
            await db.Models.CountAsync(ct)
        );
    }

    public async Task<DemoResultDto> DeleteAsync(int userId, CancellationToken ct)
    {
        List<int> firmIds = await db.Firms.Where(f => f.IsDemo).Select(f => f.Id).ToListAsync(ct);
        List<int> accountIds = await db.Accounts.Where(a => a.IsDemo || firmIds.Contains(a.FirmId)).Select(a => a.Id).ToListAsync(ct);
        List<int> proposalIds = await db.Proposals.Where(p => accountIds.Contains(p.AccountId)).Select(p => p.Id).ToListAsync(ct);

        await db.InTransactionAsync(
            async () =>
            {
                // Same rule as deleting a firm or an account: never under an approved or executing proposal or an order
                // still open on a venue (a demo account may trade on a testnet venue).
                if (await AccountDeletion.BlockerAsync(db, accountIds, ct) is { } blocker)
                {
                    throw new DemoDeletionBlockedException(blocker);
                }

                await db
                    .AuditEvents.Where(x =>
                        (x.SubjectType == AuditTypes.Proposal && proposalIds.Contains(x.SubjectId))
                        || (x.SubjectType == AuditTypes.Account && accountIds.Contains(x.SubjectId))
                        || (x.SubjectType == AuditTypes.Firm && firmIds.Contains(x.SubjectId))
                    )
                    .ExecuteDeleteAsync(ct);
                await AccountDeletion.DeleteAccountsAsync(db, accountIds, ct);
                await db.Firms.Where(x => firmIds.Contains(x.Id)).ExecuteDeleteAsync(ct);
                RiaAudit.Add(db, "DemoDeleted", AuditTypes.Demo, 0, userId, new { firms = firmIds.Count, accounts = accountIds.Count, proposals = proposalIds.Count });
                await db.SaveChangesAsync(ct);
            },
            ct
        );
        db.ChangeTracker.Clear();
        return new DemoResultDto(firmIds.Count, accountIds.Count, 0);
    }

    private async Task<Dictionary<string, ModelInfo>> LoadModelsAsync(CancellationToken ct)
    {
        var rows = await db
            .Models.AsNoTracking()
            .Where(m => m.CurrentVersionId != null)
            .Join(db.ModelVersions, m => m.CurrentVersionId, v => v.Id, (m, v) => new { m.Id, m.Code, VersionId = v.Id, v.DefinitionJson })
            .ToListAsync(ct);
        return rows.ToDictionary(
            r => r.Code,
            r => new ModelInfo(r.Id, r.VersionId, r.Code, ModelTraits.Parse(r.DefinitionJson)),
            StringComparer.OrdinalIgnoreCase
        );
    }

    private async Task SeedFirmAsync(
        int firmNo,
        DemoFirmSpec spec,
        Dictionary<string, ModelInfo> models,
        DemoMarket market,
        DateTime[] dates,
        int userId,
        CancellationToken ct
    )
    {
        var policy = new RiaPolicy
        {
            ApprovedModelCodes = models
                .Values.Where(m => spec.DerivativesAllowed || !ModelTraits.RequiresDerivatives(m.Definition))
                .Where(m => spec.OptionsAllowed || !ModelTraits.RequiresOptions(m.Definition))
                .Select(m => m.Code)
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToList(),
            RestrictedAssets = spec.RestrictedAssets.ToList(),
            MaxWeightPerAsset = 0.85m,
            MaxOrderUsdWithoutRiaApproval = 1_000_000m,
            DerivativesAllowed = spec.DerivativesAllowed,
            OptionsAllowed = spec.OptionsAllowed,
        };
        var firm = new RiaFirm
        {
            Name = spec.Name,
            LegalName = spec.LegalName,
            CrdNumber = spec.CrdNumber,
            Status = RiaFirmStatus.Active,
            ContactName = spec.ContactName,
            ContactEmail = spec.ContactEmail,
            PlatformFeeBps = spec.PlatformFeeBps,
            PolicyJson = RiaJson.Serialize(policy),
            IsDemo = true,
            CreatedAt = dates[0],
            CreatedByUserId = userId,
        };

        var accounts = new List<(RiaAccount Account, DemoAccountSpec Spec, ModelInfo? Model)>();
        foreach (DemoAccountSpec a in spec.Accounts)
        {
            ModelInfo? model = a.ModelCode is not null && models.TryGetValue(a.ModelCode, out ModelInfo? m) ? m : null;
            var account = new RiaAccount
            {
                Name = a.Name,
                AccountType = a.Type,
                Custodian = a.Custodian,
                Stage = model is null ? RiaAccountStage.Funded : RiaAccountStage.Invested,
                Mode = ExecutionMode.Paper,
                IsDemo = true,
                DerivativesAllowed = model is not null && ModelTraits.RequiresDerivatives(model.Definition),
                OptionsAllowed = model is not null && ModelTraits.RequiresOptions(model.Definition),
                RestrictionsJson = RiaJson.Serialize(new RiaAccountRestrictions()),
                CashAsset = model?.Definition.CashAsset ?? "USDC",
                // Changed from Katalepsis (250,000 and 2,500,000 for every account): the caps follow the size of the
                // account, so reshaping a large account's index in one go is not stopped by a cap meant for a small one.
                MaxOrderUsd = Math.Max(250_000m, Math.Round(a.StartNavUsd * 0.25m, 0)),
                MaxDailyNotionalUsd = Math.Max(2_500_000m, Math.Round(a.StartNavUsd * 2m, 0)),
                CreatedAt = dates[0],
                CreatedByUserId = userId,
            };
            firm.Accounts.Add(account);
            accounts.Add((account, a, model));
        }

        db.Firms.Add(firm);
        await db.SaveChangesAsync(ct);

        Dictionary<string, ModelDefinition> definitions = models.ToDictionary(m => m.Key, m => m.Value.Definition, StringComparer.OrdinalIgnoreCase);
        var histories = new List<(RiaAccount Account, ModelInfo? Model, List<WeekState> History, DemoDrift Drift)>();
        foreach ((RiaAccount account, DemoAccountSpec accountSpec, ModelInfo? model) in accounts)
        {
            if (model is not null)
            {
                db.Subscriptions.Add(
                    new RiaSubscription
                    {
                        AccountId = account.Id,
                        ModelId = model.ModelId,
                        ModelVersionId = model.VersionId,
                        StartedAt = dates[0],
                        CreatedByUserId = userId,
                    }
                );
            }

            List<WeekState> history = BuildHistory(accountSpec, model?.Definition, market, dates, definitions);
            foreach (WeekState w in history)
            {
                db.PositionSnapshots.Add(
                    new RiaPositionSnapshot
                    {
                        AccountId = account.Id,
                        AsOf = w.AsOf,
                        NavUsd = Math.Round(w.NavUsd, 2),
                        HoldingsJson = RiaJson.Serialize(w.Lines),
                        Source = SnapshotSource,
                    }
                );
            }

            WeekState last = history[^1];
            foreach (HoldingLine line in last.Lines)
            {
                db.PaperHoldings.Add(
                    new RiaPaperHolding
                    {
                        AccountId = account.Id,
                        Instrument = Enum.Parse<InstrumentType>(line.Instrument),
                        Symbol = line.Instrument == "Option" ? line.Symbol : line.Asset,
                        Quantity = line.Quantity,
                        AverageCost = line.Instrument == "Spot" ? market.Price(line.Asset, DemoData.Weeks / 2) : line.PriceUsd,
                        UpdatedAt = last.AsOf,
                    }
                );
            }

            histories.Add((account, model, history, accountSpec.Drift));
        }

        await db.SaveChangesAsync(ct);
        await SeedProposalsAsync(firmNo, histories, market, ct);
    }

    // ---------------------------------------------------------------- history

    private static List<WeekState> BuildHistory(
        DemoAccountSpec spec,
        ModelDefinition? definition,
        DemoMarket market,
        DateTime[] dates,
        Dictionary<string, ModelDefinition> definitions
    )
    {
        var states = new List<WeekState>(dates.Length);
        if (definition is null)
        {
            foreach ((DateTime asOf, int t) in dates.Select((d, i) => (d, i)))
            {
                states.Add(new WeekState(t, asOf, spec.StartNavUsd, null, [CashLine("USDC", spec.StartNavUsd, null)]));
            }

            return states;
        }

        decimal band = definition.Rebalance.Band;
        decimal nav = spec.StartNavUsd;
        DemoTarget? previous = null;
        for (int t = 0; t < dates.Length; t++)
        {
            DemoTarget target = DemoTargets.For(definition, market, t, code => definitions.GetValueOrDefault(code));
            if (previous is not null)
            {
                nav *= 1m + Math.Max(-0.5m, WeeklyReturn(previous, market, t));
            }

            bool final = t == dates.Length - 1;
            Dictionary<string, decimal> spot = final
                ? DesignedDrift(target, band, spec.Drift)
                : NoiseDrift(target, band, new DemoRandom(DemoRandom.Seed($"{spec.Name}#{t}")));
            states.Add(new WeekState(t, dates[t], nav, target, Lines(target, spot, nav, market, t, dates[t])));
            previous = target;
        }

        return states;
    }

    private static decimal WeeklyReturn(DemoTarget held, DemoMarket market, int t)
    {
        decimal r = held.Spot.Sum(w => w.Value * market.Return(w.Key, t));
        r += held.Perp.Sum(w => w.Value * market.Return(w.Key, t) - w.Value * DemoMarket.Profile(w.Key).FundingAnnualized / 52m);
        foreach (DemoOptionLeg leg in held.Options)
        {
            decimal ru = market.Return(leg.Underlying, t);
            decimal cover = leg.CashSecured ? held.Spot.GetValueOrDefault(held.CashAsset) : held.Spot.GetValueOrDefault(leg.Underlying);
            decimal premium = Math.Abs(leg.Weight) / 12m;
            // Changed from Katalepsis, where the put side read (1 - moneyness) / 2 - ru: that pays a put on every week the
            // underlying does not rise, so an account holding one grew about 10% a week. A put pays when the fall is
            // deeper than its distance out of the money, as the call side already does for a rise.
            decimal moved = leg.Right == OptionRight.Call ? Math.Max(0m, ru - (leg.Moneyness - 1m) / 2m) : Math.Max(0m, -ru - (1m - leg.Moneyness) / 2m);
            r += leg.IsShort ? premium - cover * moved : -premium + cover * moved;
        }

        return r;
    }

    /// <summary>Small deterministic noise around the target, absorbed by cash (or the largest asset).</summary>
    private static Dictionary<string, decimal> NoiseDrift(DemoTarget target, decimal band, DemoRandom rng)
    {
        var spot = new Dictionary<string, decimal>(target.Spot);
        List<string> risky = spot.Keys.Where(k => k != target.CashAsset).OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (risky.Count == 0)
        {
            return spot;
        }

        string absorber = spot.ContainsKey(target.CashAsset) ? target.CashAsset : risky.OrderByDescending(k => spot[k]).First();
        decimal scale = band * 0.3m / (decimal)Math.Sqrt(risky.Count);
        foreach (string asset in risky.Where(a => a != absorber))
        {
            decimal d = Math.Round(scale * (decimal)Math.Clamp(rng.NextGaussian(), -1.0, 1.0), 6);
            d = Math.Max(d, -spot[asset]);
            if (spot[absorber] - d < 0)
            {
                continue;
            }

            spot[asset] += d;
            spot[absorber] -= d;
        }

        return spot;
    }

    /// <summary>Final-week drift chosen per account so the demo shows in-band, at-edge and out-of-band accounts.</summary>
    internal static Dictionary<string, decimal> DesignedDrift(DemoTarget target, decimal band, DemoDrift drift)
    {
        var spot = new Dictionary<string, decimal>(target.Spot);
        decimal factor = drift switch
        {
            DemoDrift.AtEdge => 1.0m,
            DemoDrift.OutOfBand => 1.6m,
            _ => 0.4m,
        };
        decimal d = Math.Round(band * factor, 6);
        List<string> ranked = spot
            .Keys.Where(k => k != target.CashAsset)
            .OrderByDescending(k => spot[k])
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();
        if (ranked.Count == 0 || d <= 0)
        {
            return spot;
        }

        string over = ranked[0];
        string? under = spot.GetValueOrDefault(target.CashAsset) >= d
            ? target.CashAsset
            : ranked.Skip(1).FirstOrDefault(k => spot[k] >= d);
        if (under is null)
        {
            return spot;
        }

        spot[over] += d;
        spot[under] -= d;
        return spot;
    }

    private static List<HoldingLine> Lines(DemoTarget target, Dictionary<string, decimal> spot, decimal nav, DemoMarket market, int t, DateTime asOf)
    {
        var lines = new List<HoldingLine>();
        foreach ((string asset, decimal weight) in spot.OrderBy(w => w.Key == target.CashAsset).ThenByDescending(w => target.Spot.GetValueOrDefault(w.Key)))
        {
            decimal price = market.Price(asset, t);
            decimal value = Math.Round(weight * nav, 2);
            lines.Add(
                new HoldingLine
                {
                    Asset = asset,
                    Instrument = "Spot",
                    Symbol = asset,
                    Quantity = price == 0 ? 0 : Math.Round(value / price, 8),
                    PriceUsd = price,
                    ValueUsd = value,
                    Weight = Math.Round(weight, 6),
                    TargetWeight = target.Spot.GetValueOrDefault(asset),
                }
            );
        }

        foreach ((string asset, decimal weight) in target.Perp.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            decimal price = market.Price(asset, t);
            decimal value = Math.Round(weight * nav, 2);
            lines.Add(
                new HoldingLine
                {
                    Asset = asset,
                    Instrument = "Perp",
                    Symbol = $"{asset}-PERP",
                    Quantity = price == 0 ? 0 : Math.Round(value / price, 8),
                    PriceUsd = price,
                    ValueUsd = value,
                    Weight = weight,
                    TargetWeight = weight,
                }
            );
        }

        foreach (DemoOptionLeg leg in target.Options)
        {
            (string name, decimal strike, _) = OptionContract(leg, market.Price(leg.Underlying, t), asOf);
            decimal cover = leg.CashSecured ? spot.GetValueOrDefault(target.CashAsset) : spot.GetValueOrDefault(leg.Underlying);
            decimal underlyingQty = leg.CashSecured ? cover * nav / strike : cover * nav / market.Price(leg.Underlying, t);
            decimal quantity = Math.Round((leg.IsShort ? -1m : 1m) * underlyingQty, 4);
            decimal value = Math.Round(leg.Weight * nav, 2);
            lines.Add(
                new HoldingLine
                {
                    Asset = leg.Underlying,
                    Instrument = "Option",
                    Symbol = name,
                    Quantity = quantity,
                    PriceUsd = quantity == 0 ? 0 : Math.Round(Math.Abs(value / quantity), 2),
                    ValueUsd = value,
                    Weight = leg.Weight,
                    TargetWeight = leg.Weight,
                }
            );
        }

        return lines;
    }

    /// <summary>Deribit-style instrument name, e.g. BTC-27NOV26-115000-C, expiring on the Friday after the tenor.</summary>
    internal static (string Name, decimal Strike, DateTime Expiry) OptionContract(DemoOptionLeg leg, decimal spot, DateTime asOf)
    {
        DateTime expiry = asOf.AddDays(30);
        while (expiry.DayOfWeek != DayOfWeek.Friday)
        {
            expiry = expiry.AddDays(1);
        }

        decimal step = spot >= 10_000m ? 1000m : spot >= 1000m ? 50m : spot >= 100m ? 5m : 0.5m;
        decimal strike = Math.Max(step, Math.Round(spot * leg.Moneyness / step) * step);
        string right = leg.Right == OptionRight.Call ? "C" : "P";
        string name = $"{leg.Underlying}-{expiry.ToString("dMMMyy", CultureInfo.InvariantCulture).ToUpperInvariant()}-{strike.ToString("0.##", CultureInfo.InvariantCulture)}-{right}";
        return (name, strike, expiry);
    }

    private static HoldingLine CashLine(string cash, decimal nav, decimal? target) =>
        new()
        {
            Asset = cash,
            Instrument = "Spot",
            Symbol = cash,
            Quantity = nav,
            PriceUsd = 1m,
            ValueUsd = nav,
            Weight = 1m,
            TargetWeight = target,
        };

    // ---------------------------------------------------------------- proposals

    private async Task SeedProposalsAsync(
        int firmNo,
        List<(RiaAccount Account, ModelInfo? Model, List<WeekState> History, DemoDrift Drift)> accounts,
        DemoMarket market,
        CancellationToken ct
    )
    {
        var invested = accounts.Where(a => a.Model is not null).ToList();
        if (invested.Count == 0)
        {
            return;
        }

        int last = DemoData.Weeks - 1;
        var plan = new List<(int AccountIndex, int Week, ProposalKind Kind, bool Pending)>
        {
            (0, 0, ProposalKind.InitialInvestment, false),
            (Math.Min(1, invested.Count - 1), last - 9, ProposalKind.Rebalance, false),
            (Math.Min(2, invested.Count - 1), last - 5, ProposalKind.Rebalance, false),
        };
        int pendingIndex = Math.Max(0, invested.FindIndex(a => a.Drift == DemoDrift.OutOfBand));
        plan.Add((pendingIndex, last, ProposalKind.Rebalance, true));

        var completed = new List<RiaProposal>();
        for (int p = 0; p < plan.Count; p++)
        {
            (int index, int week, ProposalKind kind, bool pending) = plan[p];
            (RiaAccount account, ModelInfo? model, List<WeekState> history, _) = invested[index];
            WeekState state = history[week];
            List<HoldingLine> before = kind == ProposalKind.InitialInvestment
                ? [CashLine(state.Target!.CashAsset, state.NavUsd, null)]
                : state.Lines;
            List<RiaProposalOrder> orders = BuildOrders(before, state, market, firmNo, p, pending);
            DateTime createdAt = state.AsOf.AddHours(pending ? 1 : 14);
            var proposal = new RiaProposal
            {
                AccountId = account.Id,
                ModelVersionId = model!.VersionId,
                Kind = kind,
                Status = pending ? ProposalStatus.PendingApproval : ProposalStatus.Completed,
                Mode = ExecutionMode.Paper,
                NavUsd = Math.Round(state.NavUsd, 2),
                TargetsJson = RiaJson.Serialize(Targets(before, state)),
                ChecksJson = RiaJson.Serialize(Checks(orders, account)),
                RequiredApprovals = ApprovalRules.ForProposal(ExecutionMode.Paper),
                CreatedAt = createdAt,
                CreatedByUserId = DemoData.DemoMakerUserId,
                ApprovedAt = pending ? null : createdAt.AddMinutes(25),
                StartedAt = pending ? null : createdAt.AddMinutes(30),
                CompletedAt = pending ? null : createdAt.AddMinutes(65),
            };
            foreach (RiaProposalOrder order in orders)
            {
                proposal.Orders.Add(order);
            }

            db.Proposals.Add(proposal);
            if (!pending)
            {
                completed.Add(proposal);
            }
        }

        await db.SaveChangesAsync(ct);
        foreach (RiaProposal proposal in completed)
        {
            db.Approvals.Add(
                new RiaApproval
                {
                    Subject = ApprovalSubject.Proposal,
                    SubjectId = proposal.Id,
                    UserId = DemoData.DemoCheckerUserId,
                    UserName = DemoData.DemoCheckerName,
                    Decision = ApprovalDecision.Approved,
                    Comment = "Within policy; approved for paper execution.",
                    CreatedAt = proposal.ApprovedAt!.Value,
                }
            );
        }

        await db.SaveChangesAsync(ct);
    }

    private static ProposalTargets Targets(List<HoldingLine> before, WeekState state)
    {
        DemoTarget target = state.Target!;
        return new ProposalTargets
        {
            NavUsd = Math.Round(state.NavUsd, 2),
            AsOf = state.AsOf,
            Target = new TargetPortfolio
            {
                SpotWeights = new Dictionary<string, decimal>(target.Spot),
                PerpWeights = new Dictionary<string, decimal>(target.Perp),
                OptionLegs = state
                    .Lines.Where(l => l.Instrument == "Option")
                    .Select(l => new OptionLegTarget(
                        l.Asset,
                        l.Symbol.EndsWith("-C", StringComparison.Ordinal) ? OptionRight.Call : OptionRight.Put,
                        decimal.Parse(l.Symbol.Split('-')[2], CultureInfo.InvariantCulture),
                        DateTime.ParseExact(l.Symbol.Split('-')[1], "dMMMyy", CultureInfo.InvariantCulture),
                        l.Quantity,
                        l.Symbol,
                        "demo"
                    ))
                    .ToList(),
                Explanation = new Dictionary<string, string> { ["source"] = "Illustrative demo targets" },
            },
            HoldingsBefore = before,
            WeightsAfter = new Dictionary<string, decimal>(target.Spot),
            EstimatedCostBps = PaperCostBps,
        };
    }

    private static List<PreTradeCheckResult> Checks(List<RiaProposalOrder> orders, RiaAccount account)
    {
        decimal largest = orders.Select(o => o.NotionalUsd).DefaultIfEmpty(0m).Max();
        return
        [
            new("restricted", "Restricted assets", true, true, "No restricted or excluded asset is bought."),
            new("max_order", "Max order size", largest <= account.MaxOrderUsd || account.MaxOrderUsd == 0, false, $"Largest order {largest:N0} USD (cap {account.MaxOrderUsd:N0} USD)."),
            new("band", "Post-trade weights within band", true, true, "All weights return to target."),
            new("wallet_usage", "Wallet not used elsewhere", true, true, "Paper mode: no venue wallet is used."),
        ];
    }

    private static List<RiaProposalOrder> BuildOrders(List<HoldingLine> before, WeekState state, DemoMarket market, int firmNo, int proposalNo, bool pending)
    {
        DemoTarget target = state.Target!;
        decimal nav = state.NavUsd;
        var drafts = new List<RiaProposalOrder>();

        IEnumerable<string> spotAssets = before
            .Where(l => l.Instrument == "Spot")
            .Select(l => l.Asset)
            .Concat(target.Spot.Keys)
            .Where(a => a != target.CashAsset)
            .Distinct()
            .OrderBy(a => a, StringComparer.Ordinal);
        foreach (string asset in spotAssets)
        {
            decimal delta = target.Spot.GetValueOrDefault(asset) - before.Where(l => l.Instrument == "Spot" && l.Asset == asset).Sum(l => l.Weight);
            AddOrder(drafts, InstrumentType.Spot, asset, target.CashAsset, $"{asset}/{target.CashAsset}", delta, nav, market.Price(asset, state.Week), reduceOnly: false);
        }

        IEnumerable<string> perpAssets = before.Where(l => l.Instrument == "Perp").Select(l => l.Asset).Concat(target.Perp.Keys).Distinct();
        foreach (string asset in perpAssets.OrderBy(a => a, StringComparer.Ordinal))
        {
            decimal after = target.Perp.GetValueOrDefault(asset);
            decimal now = before.Where(l => l.Instrument == "Perp" && l.Asset == asset).Sum(l => l.Weight);
            AddOrder(drafts, InstrumentType.Perp, asset, target.CashAsset, $"{asset}-PERP", after - now, nav, market.Price(asset, state.Week), Math.Abs(after) < Math.Abs(now));
        }

        HashSet<string> held = before.Where(l => l.Instrument == "Option").Select(l => l.Symbol).ToHashSet();
        foreach (HoldingLine leg in state.Lines.Where(l => l.Instrument == "Option" && !held.Contains(l.Symbol)))
        {
            string[] parts = leg.Symbol.Split('-');
            drafts.Add(
                new RiaProposalOrder
                {
                    Instrument = InstrumentType.Option,
                    Symbol = leg.Symbol,
                    BaseAsset = leg.Asset,
                    QuoteAsset = target.CashAsset,
                    Side = leg.Quantity < 0 ? RiaOrderSide.Sell : RiaOrderSide.Buy,
                    Quantity = Math.Abs(leg.Quantity),
                    ReferencePrice = leg.PriceUsd,
                    NotionalUsd = Math.Abs(leg.ValueUsd),
                    OptionRight = parts[3] == "C" ? OptionRight.Call : OptionRight.Put,
                    Strike = decimal.Parse(parts[2], CultureInfo.InvariantCulture),
                    Expiry = DateTime.SpecifyKind(DateTime.ParseExact(parts[1], "dMMMyy", CultureInfo.InvariantCulture), DateTimeKind.Utc).AddHours(8),
                    Style = ExecutionStyle.Limit,
                }
            );
        }

        // Sells first so their proceeds fund the buys.
        List<RiaProposalOrder> ordered = drafts.OrderBy(o => o.Side == RiaOrderSide.Buy).ThenByDescending(o => o.NotionalUsd).ToList();
        DateTime placedAt = state.AsOf.AddHours(14).AddMinutes(30);
        for (int i = 0; i < ordered.Count; i++)
        {
            RiaProposalOrder o = ordered[i];
            o.Sequence = i + 1;
            o.TwapMinutes = o.Style == ExecutionStyle.Twap ? 30 : 0;
            if (pending)
            {
                o.Status = RiaOrderStatus.Pending;
                continue;
            }

            decimal slip = o.Side == RiaOrderSide.Buy ? 1.0004m : 0.9996m;
            o.Status = RiaOrderStatus.Filled;
            o.FilledQuantity = o.Quantity;
            o.AveragePrice = Math.Round(o.ReferencePrice * slip, 8);
            o.FeesUsd = Math.Round(o.NotionalUsd * 0.0006m, 2);
            string clientOrderId = $"RIA-DEMO-{firmNo + 1}-{proposalNo + 1}-{i + 1}";
            o.ChildOrders.Add(
                new RiaOrder
                {
                    ClientOrderId = clientOrderId,
                    VenueOrderId = $"PAPER-{firmNo + 1}{proposalNo + 1:00}{i + 1:000}",
                    Quantity = o.Quantity,
                    LimitPrice = o.Style == ExecutionStyle.Limit ? o.ReferencePrice : null,
                    Status = RiaOrderStatus.Filled,
                    FilledQuantity = o.Quantity,
                    AveragePrice = o.AveragePrice,
                    Fee = o.FeesUsd,
                    FeeAsset = o.QuoteAsset,
                    PlacedAt = placedAt,
                    UpdatedAt = placedAt.AddMinutes(30),
                    Fills =
                    {
                        new RiaFill
                        {
                            Quantity = o.Quantity,
                            Price = o.AveragePrice,
                            Fee = o.FeesUsd,
                            FeeAsset = o.QuoteAsset,
                            VenueTradeId = $"{clientOrderId}-F1",
                            TradeTime = placedAt.AddMinutes(30),
                        },
                    },
                }
            );
        }

        return ordered;
    }

    private static void AddOrder(
        List<RiaProposalOrder> orders,
        InstrumentType instrument,
        string asset,
        string quote,
        string symbol,
        decimal deltaWeight,
        decimal nav,
        decimal price,
        bool reduceOnly
    )
    {
        decimal notional = Math.Round(Math.Abs(deltaWeight) * nav, 2);
        if (notional < MinOrderUsd || price <= 0)
        {
            return;
        }

        orders.Add(
            new RiaProposalOrder
            {
                Instrument = instrument,
                Symbol = symbol,
                BaseAsset = asset,
                QuoteAsset = quote,
                Side = deltaWeight > 0 ? RiaOrderSide.Buy : RiaOrderSide.Sell,
                Quantity = Math.Round(notional / price, 8),
                ReferencePrice = price,
                NotionalUsd = notional,
                Leverage = instrument == InstrumentType.Perp ? 1 : null,
                ReduceOnly = reduceOnly,
                Style = ExecutionStyle.Twap,
            }
        );
    }
}

/// <summary>Demo data cannot be deleted right now: an account has a proposal in flight or an order open on a venue.</summary>
public sealed class DemoDeletionBlockedException(string message) : Exception(message);

/// <summary>Added here: the example data needs real prices and they could not be read.</summary>
public sealed class DemoDataUnavailableException(string message) : Exception(message);
