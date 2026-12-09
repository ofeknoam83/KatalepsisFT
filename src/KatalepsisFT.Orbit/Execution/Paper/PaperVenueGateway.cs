// Copied from Katalepsis Horizen.Ria/Execution/Paper/PaperVenueGateway.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace KatalepsisFT.Orbit.Execution.Paper;

/// <summary>
/// Paper mode: never calls a venue. Holdings live in RiaPaperHolding (cash, spot, signed perps, signed options).
/// Orders fill immediately and in full at the reference price (<see cref="VenueOrderRequest.LimitPrice"/>) moved
/// against us by <see cref="RiaPlatformOptions.PaperCostBps"/>. Perp realised PnL and option premiums are booked to
/// the cash asset; funding is not simulated.
/// </summary>
public sealed class PaperVenueGateway(RiaDbContext db, IOptions<RiaPlatformOptions> options, TimeProvider time) : IVenueGateway
{
    public const string VenueOrderIdPrefix = "PAPER-";

    public ExecutionMode Mode => ExecutionMode.Paper;

    public async Task<VenueHoldings> GetHoldingsAsync(
        RiaAccount account,
        IReadOnlyList<RiaAccountWallet> wallets,
        CancellationToken cancellationToken
    )
    {
        List<RiaPaperHolding> rows = await db.PaperHoldings.AsNoTracking().Where(h => h.AccountId == account.Id).ToListAsync(cancellationToken);
        return new VenueHoldings
        {
            SpotQuantities = Sum(rows, InstrumentType.Spot),
            PerpQuantities = Sum(rows, InstrumentType.Perp),
            OptionQuantities = Sum(rows, InstrumentType.Option),
        };
    }

    public async Task<VenueOrderResult> PlaceOrderAsync(VenueOrderRequest request, CancellationToken cancellationToken)
    {
        if (request.Mode != ExecutionMode.Paper)
        {
            return Reject($"The paper gateway cannot place {request.Mode} orders.");
        }

        if (!RiaClientOrderIds.IsModuleOrder(request.ClientOrderId))
        {
            return Reject("Client order id must start with RIA-.");
        }

        if (request.Quantity <= 0)
        {
            return Reject("Quantity must be positive.");
        }

        if (request.LimitPrice is not decimal reference || reference <= 0)
        {
            return Reject("Paper orders need a reference price.");
        }

        string? cashAsset = await db.Accounts.AsNoTracking().Where(a => a.Id == request.AccountId).Select(a => a.CashAsset).FirstOrDefaultAsync(cancellationToken);
        if (cashAsset is null)
        {
            return Reject($"Account {request.AccountId} not found.");
        }

        decimal cost = options.Value.PaperCostBps / 10_000m;
        decimal price = request.Side == RiaOrderSide.Buy ? reference * (1 + cost) : reference * (1 - cost);
        price = Math.Round(price, 10);
        bool buy = request.Side == RiaOrderSide.Buy;
        DateTime now = time.GetUtcNow().UtcDateTime;
        RiaPaperHolding cash = await HoldingAsync(request.AccountId, InstrumentType.Spot, RiaAssets.Normalize(cashAsset), now, cancellationToken);
        decimal quantity = request.Quantity;

        switch (request.Instrument)
        {
            case InstrumentType.Spot:
            {
                RiaPaperHolding asset = await HoldingAsync(request.AccountId, InstrumentType.Spot, RiaAssets.Normalize(request.BaseAsset), now, cancellationToken);
                if (buy)
                {
                    if (cash.Quantity < quantity * price)
                    {
                        quantity = OrderBuilder.Truncate(Math.Max(0m, cash.Quantity) / price, OrderBuilder.QuantityDecimals);
                    }

                    if (quantity <= 0)
                    {
                        return Reject(OutOfCash);
                    }

                    asset.AverageCost = asset.Quantity + quantity == 0 ? 0m : (asset.Quantity * asset.AverageCost + quantity * price) / (asset.Quantity + quantity);
                    asset.Quantity += quantity;
                    cash.Quantity -= quantity * price;
                }
                else
                {
                    quantity = Math.Min(quantity, Math.Max(0m, asset.Quantity));
                    if (quantity <= 0)
                    {
                        return Reject($"Insufficient paper {request.BaseAsset} balance.");
                    }

                    asset.Quantity -= quantity;
                    cash.Quantity += quantity * price;
                }

                asset.UpdatedAt = now;
                break;
            }
            case InstrumentType.Perp:
            {
                RiaPaperHolding position = await HoldingAsync(request.AccountId, InstrumentType.Perp, RiaAssets.Normalize(request.BaseAsset), now, cancellationToken);
                decimal signed = buy ? quantity : -quantity;
                (decimal newQuantity, decimal newEntry) = AccountData.Accumulate(position.Quantity, position.AverageCost, signed, price);
                if (position.Quantity != 0 && Math.Sign(position.Quantity) != Math.Sign(signed))
                {
                    decimal closed = Math.Min(Math.Abs(signed), Math.Abs(position.Quantity));
                    cash.Quantity += closed * (price - position.AverageCost) * Math.Sign(position.Quantity);
                }

                position.Quantity = newQuantity;
                position.AverageCost = newEntry;
                position.UpdatedAt = now;
                break;
            }
            case InstrumentType.Option:
            {
                string name = (request.InstrumentName ?? string.Empty).Trim().ToUpperInvariant();
                if (name.Length == 0)
                {
                    return Reject("Option orders need an instrument name.");
                }

                RiaPaperHolding position = await HoldingAsync(request.AccountId, InstrumentType.Option, name, now, cancellationToken);
                decimal signed = buy ? quantity : -quantity;
                (decimal newQuantity, decimal newAverage) = AccountData.Accumulate(position.Quantity, position.AverageCost, signed, price);
                position.Quantity = newQuantity;
                position.AverageCost = newAverage;
                position.UpdatedAt = now;
                cash.Quantity += buy ? -quantity * price : quantity * price;
                break;
            }
            default:
                return Reject($"Unknown instrument {request.Instrument}.");
        }

        cash.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        return new VenueOrderResult
        {
            Success = true,
            VenueOrderId = VenueOrderIdPrefix + Guid.NewGuid().ToString("N"),
            Status = RiaOrderStatus.Filled,
            FilledQuantity = quantity,
            AveragePrice = price,
            Fee = 0m,
            FeeAsset = RiaAssets.Normalize(cashAsset),
        };
    }

    public async Task<VenueOrderResult> GetOrderStatusAsync(VenueOrderRequest request, string venueOrderId, CancellationToken cancellationToken)
    {
        RiaOrder? order = string.IsNullOrEmpty(venueOrderId)
            ? null
            : await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.VenueOrderId == venueOrderId, cancellationToken);
        return order is null
            ? Reject("Paper order not found.")
            : new VenueOrderResult
            {
                Success = true,
                VenueOrderId = order.VenueOrderId,
                Status = order.Status,
                FilledQuantity = order.FilledQuantity,
                AveragePrice = order.AveragePrice,
                Fee = order.Fee,
                FeeAsset = order.FeeAsset,
            };
    }

    /// <summary>Paper orders fill immediately, so there is never anything to cancel.</summary>
    public Task<bool> CancelOrderAsync(VenueOrderRequest request, string venueOrderId, CancellationToken cancellationToken) => Task.FromResult(true);

    private async Task<RiaPaperHolding> HoldingAsync(int accountId, InstrumentType instrument, string symbol, DateTime now, CancellationToken cancellationToken)
    {
        RiaPaperHolding? holding =
            db.PaperHoldings.Local.FirstOrDefault(h => h.AccountId == accountId && h.Instrument == instrument && string.Equals(h.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
            ?? await db.PaperHoldings.FirstOrDefaultAsync(h => h.AccountId == accountId && h.Instrument == instrument && h.Symbol == symbol, cancellationToken);
        if (holding is null)
        {
            holding = new RiaPaperHolding { AccountId = accountId, Instrument = instrument, Symbol = symbol, UpdatedAt = now };
            db.PaperHoldings.Add(holding);
        }

        return holding;
    }

    private static Dictionary<string, decimal> Sum(IEnumerable<RiaPaperHolding> rows, InstrumentType instrument) =>
        rows.Where(r => r.Instrument == instrument && r.Quantity != 0)
            .GroupBy(r => r.Symbol.Trim().ToUpperInvariant())
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity), StringComparer.OrdinalIgnoreCase);

    /// <summary>Added here as a name for the text Katalepsis writes inline: the executor recognises a buy the cash cannot pay.</summary>
    public const string OutOfCash = "Insufficient paper cash.";

    private static VenueOrderResult Reject(string error) => new() { Success = false, Status = RiaOrderStatus.Rejected, Error = error };
}
