using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Tax;

public sealed record TaxSettingsDto(decimal ShortTermRate, decimal LongTermRate, decimal HarvestThresholdUsd, string LotMethod);

public sealed record TaxAssetDto(string Asset, int Lots, decimal Quantity, decimal CostUsd, decimal ValueUsd, decimal UnrealisedGainUsd, decimal HarvestableLossUsd);

public sealed record RealisedGainDto(int Id, string Asset, decimal Quantity, DateTime AcquiredAt, DateTime DisposedAt, decimal ProceedsUsd, decimal CostUsd, decimal GainUsd, bool LongTerm, int? ProposalId);

public sealed record RealisedTotalsDto(int Year, decimal ShortTermUsd, decimal LongTermUsd, decimal TotalUsd);

/// <param name="Taxable">False for an account whose gains are not taxed as they arise (an IRA); nothing is harvested there.</param>
/// <param name="HarvestableLossUsd">Losses, as a positive figure, on the lots whose loss is at least the threshold.</param>
/// <param name="EstimatedTaxSavingUsd">What realising those losses would save at the account's rates, if there are gains to set them against.</param>
public sealed record TaxDto(
    bool Taxable,
    string? NotTaxableReason,
    TaxSettingsDto Settings,
    DateTime? PricesAsOf,
    IReadOnlyList<LotView> Lots,
    IReadOnlyList<TaxAssetDto> Assets,
    decimal CostUsd,
    decimal ValueUsd,
    decimal UnrealisedGainUsd,
    decimal UnrealisedLossUsd,
    decimal HarvestableLossUsd,
    decimal EstimatedTaxSavingUsd,
    RealisedTotalsDto RealisedThisYear,
    IReadOnlyList<RealisedGainDto> Realised
);

public sealed record TaxSummaryRow(int AccountId, string AccountName, int FirmId, string FirmName, bool Taxable, decimal UnrealisedGainUsd, decimal HarvestableLossUsd, decimal EstimatedTaxSavingUsd);

public sealed record TaxSummaryDto(IReadOnlyList<TaxSummaryRow> Accounts, int AccountsWithLosses, decimal HarvestableLossUsd, decimal EstimatedTaxSavingUsd);

public sealed record TaxSettingsInput(decimal ShortTermRate, decimal LongTermRate, decimal HarvestThresholdUsd);

/// <summary>
/// Written here, not copied. Keeps an account's tax lots in step with its fills and reads them back valued. A buy
/// opens a lot; a sell closes lots highest cost first and records what each made or lost. Spot holdings only:
/// perpetuals and options are not kept in lots. Prices for the views are those of the account's latest valuation,
/// so the tax page and the holdings above it always agree.
/// </summary>
public sealed class TaxService(RiaDbContext db, TimeProvider time)
{
    public const string LotMethod = "Highest cost first";
    public const int RealisedShown = 200;

    public static bool IsTaxable(RiaAccount account) => account.AccountType != RiaAccountType.Ira;

    public static string? NotTaxableReason(RiaAccount account) =>
        IsTaxable(account) ? null : "A retirement account: gains and losses inside it are not taxed as they arise, so there is nothing to harvest.";

    /// <summary>Turns the account's spot fills since the last run into lots and realised gains. Returns how many fills it took in.</summary>
    public async Task<int> SyncFillsAsync(int accountId, CancellationToken cancellationToken)
    {
        int taken = 0;
        await Features.Common.RiaDbExtensions.InTransactionAsync(db, async () => taken = await SyncLockedAsync(accountId, cancellationToken), cancellationToken);
        return taken;
    }

    /// <summary>
    /// The work of <see cref="SyncFillsAsync"/>, inside its transaction. The account's profile row is locked first, so
    /// the worker (after an execution) and the web service (before a harvest) take turns; and because lots, gains and
    /// the mark of how far the fills were read commit together, a run that is cut off leaves nothing half done.
    /// </summary>
    private async Task<int> SyncLockedAsync(int accountId, CancellationToken cancellationToken)
    {
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO orbit_tax_profiles (account_id, short_term_rate, long_term_rate, harvest_threshold_usd, last_fill_id) VALUES ({accountId}, {TaxDefaults.ShortTermRate}, {TaxDefaults.LongTermRate}, {TaxDefaults.HarvestThresholdUsd}, 0) ON CONFLICT (account_id) DO NOTHING",
                cancellationToken
            );
            await db.Database.ExecuteSqlAsync($"SELECT account_id FROM orbit_tax_profiles WHERE account_id = {accountId} FOR UPDATE", cancellationToken);
        }

        RiaTaxProfile profile = await ProfileAsync(accountId, track: true, cancellationToken);
        int from = profile.LastFillId;
        var fills = await db
            .Fills.AsNoTracking()
            .Where(f => f.Id > from && f.Order!.ProposalOrder!.Proposal!.AccountId == accountId && f.Order.ProposalOrder.Instrument == InstrumentType.Spot)
            .OrderBy(f => f.Id)
            .Select(f => new
            {
                f.Id,
                f.Quantity,
                f.Price,
                f.TradeTime,
                f.Order!.ProposalOrder!.BaseAsset,
                f.Order.ProposalOrder.Side,
                f.Order.ProposalOrder.ProposalId,
            })
            .ToListAsync(cancellationToken);
        if (fills.Count == 0)
        {
            return 0;
        }

        List<RiaTaxLot> lots = await db.TaxLots.Where(l => l.AccountId == accountId && l.RemainingQuantity > 0m).ToListAsync(cancellationToken);
        foreach (var fill in fills.Where(f => f.Quantity > 0m && f.Price > 0m))
        {
            string asset = RiaAssets.Normalize(fill.BaseAsset);
            if (fill.Side == RiaOrderSide.Buy)
            {
                var lot = new RiaTaxLot
                {
                    AccountId = accountId,
                    Asset = asset,
                    AcquiredAt = fill.TradeTime,
                    Quantity = fill.Quantity,
                    RemainingQuantity = fill.Quantity,
                    CostPerUnitUsd = fill.Price,
                    FillId = fill.Id,
                };
                db.TaxLots.Add(lot);
                lots.Add(lot);
                // Saved at once (inside the transaction) so a later sell in the same run can name the lot it closes.
                await db.SaveChangesAsync(cancellationToken);
            }
            else
            {
                db.RealisedGains.AddRange(TaxLotLedger.Dispose(accountId, asset, lots.Where(l => l.Asset == asset), fill.Quantity, fill.Price, fill.TradeTime, fill.Id, fill.ProposalId));
            }
        }

        profile.LastFillId = fills[^1].Id;
        await db.SaveChangesAsync(cancellationToken);
        return fills.Count;
    }

    /// <summary>Null when the account does not exist.</summary>
    public async Task<TaxDto?> GetAsync(int accountId, CancellationToken cancellationToken)
    {
        RiaAccount? account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return null;
        }

        RiaTaxProfile profile = await ProfileAsync(accountId, track: false, cancellationToken);
        DateTime now = time.GetUtcNow().UtcDateTime;
        (Dictionary<string, decimal> prices, DateTime? asOf) = await LatestPricesAsync(accountId, cancellationToken);
        List<RiaTaxLot> open = await db.TaxLots.AsNoTracking().Where(l => l.AccountId == accountId && l.RemainingQuantity > 0m).ToListAsync(cancellationToken);
        bool taxable = IsTaxable(account);
        List<LotView> valued = open.Select(l => TaxLotLedger.View(l, prices.GetValueOrDefault(l.Asset), now)).ToList();
        List<LotView> lots = (taxable ? TaxLotLedger.MarkHarvestable(valued, profile.HarvestThresholdUsd) : valued)
            .OrderBy(l => l.GainUsd)
            .ThenBy(l => l.Asset, StringComparer.Ordinal)
            .ToList();

        List<TaxAssetDto> assets = lots
            .GroupBy(l => l.Asset, StringComparer.Ordinal)
            .Select(g => new TaxAssetDto(g.Key, g.Count(), g.Sum(l => l.Quantity), g.Sum(l => l.CostUsd), g.Sum(l => l.ValueUsd), g.Sum(l => l.GainUsd), -g.Where(l => l.Harvestable).Sum(l => l.GainUsd)))
            .OrderBy(a => a.UnrealisedGainUsd)
            .ToList();

        DateTime yearStart = new(now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        List<RiaRealisedGain> realised = await db.RealisedGains.AsNoTracking().Where(g => g.AccountId == accountId).OrderByDescending(g => g.DisposedAt).ThenByDescending(g => g.Id).Take(RealisedShown).ToListAsync(cancellationToken);
        var thisYear = await db
            .RealisedGains.AsNoTracking()
            .Where(g => g.AccountId == accountId && g.DisposedAt >= yearStart)
            .GroupBy(g => g.LongTerm)
            .Select(g => new { LongTerm = g.Key, Total = g.Sum(x => x.GainUsd) })
            .ToListAsync(cancellationToken);
        decimal shortTerm = thisYear.Where(x => !x.LongTerm).Sum(x => x.Total);
        decimal longTerm = thisYear.Where(x => x.LongTerm).Sum(x => x.Total);
        List<LotView> harvestable = lots.Where(l => l.Harvestable).ToList();

        return new TaxDto(
            taxable,
            NotTaxableReason(account),
            new TaxSettingsDto(profile.ShortTermRate, profile.LongTermRate, profile.HarvestThresholdUsd, LotMethod),
            asOf,
            lots,
            assets,
            lots.Sum(l => l.CostUsd),
            lots.Sum(l => l.ValueUsd),
            lots.Where(l => l.GainUsd > 0m).Sum(l => l.GainUsd),
            -lots.Where(l => l.GainUsd < 0m).Sum(l => l.GainUsd),
            -harvestable.Sum(l => l.GainUsd),
            TaxLotLedger.EstimatedSaving(harvestable, profile.ShortTermRate, profile.LongTermRate),
            new RealisedTotalsDto(now.Year, shortTerm, longTerm, shortTerm + longTerm),
            realised.Select(g => new RealisedGainDto(g.Id, g.Asset, g.Quantity, g.AcquiredAt, g.DisposedAt, g.ProceedsUsd, g.CostUsd, g.GainUsd, g.LongTerm, g.ProposalId)).ToList()
        );
    }

    /// <summary>What could be harvested across the accounts of one firm, or of all of them.</summary>
    public async Task<TaxSummaryDto> SummaryAsync(int? firmId, CancellationToken cancellationToken)
    {
        var accounts = await db
            .Accounts.AsNoTracking()
            .Where(a => a.Stage != RiaAccountStage.Closed && (firmId == null || a.FirmId == firmId))
            .Select(a => new { Account = a, FirmName = a.Firm!.Name })
            .ToListAsync(cancellationToken);
        var rows = new List<TaxSummaryRow>();
        foreach (var entry in accounts)
        {
            TaxDto? tax = await GetAsync(entry.Account.Id, cancellationToken);
            if (tax is null || tax.Lots.Count == 0)
            {
                continue;
            }

            rows.Add(new TaxSummaryRow(entry.Account.Id, entry.Account.Name, entry.Account.FirmId, entry.FirmName, tax.Taxable, tax.UnrealisedGainUsd - tax.UnrealisedLossUsd, tax.HarvestableLossUsd, tax.EstimatedTaxSavingUsd));
        }

        return new TaxSummaryDto(
            rows.OrderByDescending(r => r.HarvestableLossUsd).ToList(),
            rows.Count(r => r.HarvestableLossUsd > 0m),
            rows.Sum(r => r.HarvestableLossUsd),
            rows.Sum(r => r.EstimatedTaxSavingUsd)
        );
    }

    /// <summary>Returns why not, or null.</summary>
    public async Task<string?> SaveSettingsAsync(int accountId, TaxSettingsInput input, int userId, CancellationToken cancellationToken)
    {
        if (input.ShortTermRate is < 0m or > 0.7m || input.LongTermRate is < 0m or > 0.7m)
        {
            return "A tax rate is between 0% and 70%.";
        }

        if (input.HarvestThresholdUsd is < 0m or > 10_000_000m)
        {
            return "The smallest loss worth harvesting is between 0 and 10,000,000 USD.";
        }

        if (!await db.Accounts.AnyAsync(a => a.Id == accountId, cancellationToken))
        {
            return "The account does not exist.";
        }

        RiaTaxProfile profile = await ProfileAsync(accountId, track: true, cancellationToken);
        profile.ShortTermRate = input.ShortTermRate;
        profile.LongTermRate = input.LongTermRate;
        profile.HarvestThresholdUsd = input.HarvestThresholdUsd;
        Features.Common.RiaAudit.Add(db, "TaxSettingsChanged", Features.Common.AuditTypes.Account, accountId, userId, input);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>The account's profile; with <paramref name="track"/> it is created when missing and saved with the caller's changes.</summary>
    public async Task<RiaTaxProfile> ProfileAsync(int accountId, bool track, CancellationToken cancellationToken)
    {
        RiaTaxProfile? profile = track
            ? await db.TaxProfiles.FirstOrDefaultAsync(p => p.AccountId == accountId, cancellationToken)
            : await db.TaxProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.AccountId == accountId, cancellationToken);
        if (profile is not null)
        {
            return profile;
        }

        profile = new RiaTaxProfile { AccountId = accountId };
        if (track)
        {
            db.TaxProfiles.Add(profile);
        }

        return profile;
    }

    /// <summary>Spot prices of the account's latest valuation.</summary>
    public async Task<(Dictionary<string, decimal> Prices, DateTime? AsOf)> LatestPricesAsync(int accountId, CancellationToken cancellationToken)
    {
        RiaPositionSnapshot? snapshot = await db.PositionSnapshots.AsNoTracking().Where(s => s.AccountId == accountId).OrderByDescending(s => s.AsOf).FirstOrDefaultAsync(cancellationToken);
        var prices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (snapshot is null)
        {
            return (prices, null);
        }

        foreach (HoldingLine line in RiaJson.Deserialize<List<HoldingLine>>(snapshot.HoldingsJson).Where(l => l.Instrument == "Spot" && l.PriceUsd > 0m))
        {
            prices[RiaAssets.Normalize(line.Asset)] = line.PriceUsd;
        }

        return (prices, snapshot.AsOf);
    }
}
