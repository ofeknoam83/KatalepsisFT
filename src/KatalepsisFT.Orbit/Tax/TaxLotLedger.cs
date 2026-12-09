namespace KatalepsisFT.Orbit.Tax;

/// <summary>One lot valued at a price.</summary>
public sealed record LotView(
    int Id,
    string Asset,
    DateTime AcquiredAt,
    decimal Quantity,
    decimal CostPerUnitUsd,
    decimal CostUsd,
    decimal PriceUsd,
    decimal ValueUsd,
    decimal GainUsd,
    decimal GainPct,
    bool LongTerm,
    int DaysHeld,
    bool Harvestable
);

/// <summary>The arithmetic of tax lots, with no database in it.</summary>
public static class TaxLotLedger
{
    /// <summary>
    /// Long term is held for more than one year, counted in calendar days as US tax does: the holding period starts
    /// the day after the purchase, so a sale on the anniversary of the purchase is still short term and one the day
    /// after is long term. A lot bought on 29 February has its anniversary on 28 February. Days are UTC days.
    /// </summary>
    public static bool IsLongTerm(DateTime acquiredAt, DateTime at) => at.Date > acquiredAt.Date.AddYears(1);

    /// <summary>The lot valued at a price. Whether it would be harvested is decided across the asset's lots, by <see cref="MarkHarvestable"/>.</summary>
    public static LotView View(RiaTaxLot lot, decimal priceUsd, DateTime now)
    {
        decimal cost = lot.RemainingQuantity * lot.CostPerUnitUsd;
        decimal value = lot.RemainingQuantity * priceUsd;
        decimal gain = value - cost;
        return new LotView(
            lot.Id,
            lot.Asset,
            lot.AcquiredAt,
            lot.RemainingQuantity,
            lot.CostPerUnitUsd,
            Math.Round(cost, 2),
            priceUsd,
            Math.Round(value, 2),
            Math.Round(gain, 2),
            cost <= 0m ? 0m : Math.Round(gain / cost, 6),
            IsLongTerm(lot.AcquiredAt, now),
            Math.Max(0, (int)(now - lot.AcquiredAt).TotalDays),
            false
        );
    }

    /// <summary>
    /// Which lots a harvest would sell. A lot counts when it is at a loss and the losses of its asset add up to at
    /// least the threshold: the threshold says when an asset is worth the trades, and once it is, every lot of it
    /// that is under water goes. The tax page and the harvest both ask here, so they cannot disagree.
    /// </summary>
    public static List<LotView> MarkHarvestable(IEnumerable<LotView> lots, decimal harvestThresholdUsd)
    {
        List<LotView> all = lots.ToList();
        HashSet<string> worthIt = all
            .Where(l => l.PriceUsd > 0m && l.GainUsd < 0m)
            .GroupBy(l => l.Asset, StringComparer.OrdinalIgnoreCase)
            .Where(g => -g.Sum(l => l.GainUsd) >= Math.Abs(harvestThresholdUsd) && -g.Sum(l => l.GainUsd) > 0m)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return all.Select(l => l with { Harvestable = l.PriceUsd > 0m && l.GainUsd < 0m && worthIt.Contains(l.Asset) }).ToList();
    }

    /// <summary>
    /// Sells <paramref name="quantity"/> out of the lots, highest cost first, so every sale realises the smallest gain
    /// or the largest loss it can. Lots are reduced in place. A quantity no lot accounts for comes back as one gain
    /// with no lot and no profit, so nothing sold goes unrecorded.
    /// </summary>
    public static List<RiaRealisedGain> Dispose(
        int accountId,
        string asset,
        IEnumerable<RiaTaxLot> lots,
        decimal quantity,
        decimal priceUsd,
        DateTime at,
        int fillId,
        int? proposalId
    )
    {
        var gains = new List<RiaRealisedGain>();
        decimal left = quantity;
        foreach (RiaTaxLot lot in lots.Where(l => l.RemainingQuantity > 0m).OrderByDescending(l => l.CostPerUnitUsd).ThenBy(l => l.AcquiredAt).ThenBy(l => l.Id))
        {
            if (left <= 0m)
            {
                break;
            }

            decimal taken = Math.Min(left, lot.RemainingQuantity);
            lot.RemainingQuantity -= taken;
            left -= taken;
            decimal proceeds = Math.Round(taken * priceUsd, 2);
            decimal cost = Math.Round(taken * lot.CostPerUnitUsd, 2);
            gains.Add(
                new RiaRealisedGain
                {
                    AccountId = accountId,
                    Asset = asset,
                    LotId = lot.Id,
                    FillId = fillId,
                    ProposalId = proposalId,
                    Quantity = taken,
                    AcquiredAt = lot.AcquiredAt,
                    DisposedAt = at,
                    ProceedsUsd = proceeds,
                    CostUsd = cost,
                    GainUsd = proceeds - cost,
                    LongTerm = IsLongTerm(lot.AcquiredAt, at),
                }
            );
        }

        // Dust left by rounding is not a sale of something unknown.
        if (left * priceUsd > 0.01m)
        {
            decimal proceeds = Math.Round(left * priceUsd, 2);
            gains.Add(
                new RiaRealisedGain
                {
                    AccountId = accountId,
                    Asset = asset,
                    LotId = null,
                    FillId = fillId,
                    ProposalId = proposalId,
                    Quantity = left,
                    AcquiredAt = at,
                    DisposedAt = at,
                    ProceedsUsd = proceeds,
                    CostUsd = proceeds,
                    GainUsd = 0m,
                    LongTerm = false,
                }
            );
        }

        return gains;
    }

    /// <summary>The tax a harvest of these lots would save: each loss at the rate its holding period carries.</summary>
    public static decimal EstimatedSaving(IEnumerable<LotView> lots, decimal shortTermRate, decimal longTermRate) =>
        Math.Round(lots.Where(l => l.GainUsd < 0m).Sum(l => -l.GainUsd * (l.LongTerm ? longTermRate : shortTermRate)), 2);
}
