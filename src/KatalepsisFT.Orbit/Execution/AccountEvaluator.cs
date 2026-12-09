// Copied from Katalepsis Horizen.Ria/Execution/AccountEvaluator.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>Everything known about an account at one moment: holdings, prices, valuation, engine target and policy outcome.</summary>
public sealed class AccountEvaluation
{
    public RiaAccount Account { get; init; } = new();
    public AccountModelContext Model { get; init; } = new();
    public IReadOnlyList<RiaAccountWallet> Wallets { get; init; } = [];
    public VenueHoldings Holdings { get; init; } = new();
    public MarketSnapshot Market { get; init; } = new();
    public AccountValuation Valuation { get; init; } = new();
    public AccountState State { get; init; } = new();
    public TargetPortfolio RawTarget { get; init; } = new();
    public PolicyOutcome Policy { get; init; } = new();

    /// <summary>The newest active link per role.</summary>
    public IReadOnlyDictionary<WalletRole, RiaAccountWallet> WalletsByRole =>
        Wallets.Where(w => w.IsActive).GroupBy(w => w.Role).ToDictionary(g => g.Key, g => g.OrderByDescending(w => w.LinkedAt).First());
}

/// <summary>Reads holdings through the gateway of the holdings source (wallets win, see <see cref="HoldingsSource"/>), values them, runs the target engine and applies policy.</summary>
public sealed class AccountEvaluator(
    RiaDbContext db,
    AccountData data,
    IVenueGatewayFactory gateways,
    MarketSnapshotLoader snapshots,
    ITargetEngine engine
)
{
    private const int PeakNavLookback = 750;

    /// <param name="account">The account with <see cref="RiaAccount.Wallets"/> loaded.</param>
    public async Task<AccountEvaluation> EvaluateAsync(
        RiaAccount account,
        AccountModelContext model,
        ProposalKind kind,
        CancellationToken cancellationToken
    )
    {
        (List<RiaAccountWallet> wallets, VenueHoldings holdings, MarketSnapshot market, AccountValuation valuation) = await ValueHoldingsAsync(
            account,
            model,
            cancellationToken
        );

        // Only executions under the current subscription count: a model switched mid-period starts with its calendar
        // due, instead of treating the previous model's holdings as this model's constituents.
        DateTime? lastRebalanceAt = await db
            .Proposals.AsNoTracking()
            .Where(p =>
                p.AccountId == account.Id
                && p.CreatedAt >= model.Subscription.StartedAt
                && (p.Status == ProposalStatus.Completed || p.Status == ProposalStatus.PartiallyCompleted)
                && p.CompletedAt != null
            )
            .OrderByDescending(p => p.CompletedAt)
            .Select(p => p.CompletedAt)
            .FirstOrDefaultAsync(cancellationToken);
        List<decimal> navs = await db
            .PositionSnapshots.AsNoTracking()
            .Where(s => s.AccountId == account.Id)
            .OrderByDescending(s => s.AsOf)
            .Take(PeakNavLookback)
            .Select(s => s.NavUsd)
            .ToListAsync(cancellationToken);

        AccountState state = AccountStateBuilder.Build(valuation, model.Definition, lastRebalanceAt, navs.Count == 0 ? 0m : navs.Max());
        if (DirectIndexing.DirectIndex.Applies(model.Definition))
        {
            // Added here. An index is rebuilt on its calendar; in between it keeps the constituents the account holds.
            // A client whose own rules changed since the last trade cannot wait for the calendar: their index is
            // rebuilt now. The same holds when rules are being tried out, and the published index ignores the account.
            bool rulesChanged = model.Restrictions.ChangedAt is DateTime changed && (lastRebalanceAt is null || changed > lastRebalanceAt);
            if (model.AsPublished || model.RebuildNow || rulesChanged)
            {
                state = new AccountState
                {
                    NavUsd = state.NavUsd,
                    SpotWeights = state.SpotWeights,
                    PerpWeights = state.PerpWeights,
                    Options = state.Options,
                    CurrentConstituents = model.AsPublished ? [] : state.CurrentConstituents,
                    LastRebalanceAt = null,
                    PeakNavUsd = state.PeakNavUsd,
                };
            }
        }
        TargetPortfolio raw = engine.Calculate(model.Definition, market, state, model.ResolveBase);
        if (DirectIndexing.DirectIndex.Applies(model.Definition))
        {
            // Added here: on an index, a client's cap on one asset hands the excess to the other constituents, not to cash.
            decimal indexCap = model.Definition.Index!.Weighting == "equal" ? 1m : model.Definition.Index.CapWeight;
            DirectIndexing.DirectIndex.ApplyCaps(raw.SpotWeights, model.Restrictions.MaxWeights, model.Definition.CashAsset, indexCap);
        }
        PolicyOutcome policy = TargetPolicy.Apply(
            raw,
            model.Definition.CashAsset,
            account.CashAsset,
            model.Policy,
            model.Restrictions,
            account.DerivativesAllowed,
            account.OptionsAllowed,
            kind
        );
        AccountValuator.ApplyTargets(valuation, policy.Target, market);

        return new AccountEvaluation
        {
            Account = account,
            Model = model,
            Wallets = wallets,
            Holdings = holdings,
            Market = market,
            Valuation = valuation,
            State = state,
            RawTarget = raw,
            Policy = policy,
        };
    }

    /// <summary>
    /// Holdings and their USD valuation without any target: what an account is worth right now. With <paramref name="model"/>
    /// null (the account follows no model) prices are loaded for the held assets and the cash asset only.
    /// </summary>
    /// <param name="account">The account with <see cref="RiaAccount.Wallets"/> loaded.</param>
    public async Task<(List<RiaAccountWallet> Wallets, VenueHoldings Holdings, MarketSnapshot Market, AccountValuation Valuation)> ValueHoldingsAsync(
        RiaAccount account,
        AccountModelContext? model,
        CancellationToken cancellationToken
    )
    {
        List<RiaAccountWallet> wallets = account.Wallets.Where(w => w.IsActive).ToList();
        IVenueGateway gateway = gateways.Get(HoldingsSource.For(account, wallets));
        VenueHoldings holdings = await gateway.GetHoldingsAsync(account, wallets, cancellationToken);

        IEnumerable<string> held = holdings
            .SpotQuantities.Where(x => x.Value != 0)
            .Select(x => x.Key)
            .Concat(holdings.PerpQuantities.Where(x => x.Value != 0).Select(x => x.Key))
            .Concat(holdings.OptionQuantities.Where(x => x.Value != 0).Select(x => OptionInstrumentNames.TryParse(x.Key)?.Underlying ?? x.Key));
        ModelDefinition definition = model?.Definition ?? PricesOnly(account.CashAsset);
        MarketSnapshot market = await snapshots.LoadAsync(definition, model?.BaseDefinitions.Values ?? [], held, cancellationToken);

        Dictionary<string, decimal> entries = await data.GetPerpEntryPricesAsync(account, cancellationToken);
        AccountValuation valuation = AccountValuator.Value(holdings, market, account.CashAsset, entries);
        return (wallets, holdings, market, valuation);
    }

    /// <summary>A definition that holds only cash: the loader then fetches prices for the held assets and nothing else.</summary>
    private static ModelDefinition PricesOnly(string cashAsset) =>
        new()
        {
            Rule = ModelRules.Static,
            CashAsset = RiaAssets.Normalize(cashAsset),
            Weights = new Dictionary<string, decimal> { [RiaAssets.Normalize(cashAsset)] = 1m },
        };
}
