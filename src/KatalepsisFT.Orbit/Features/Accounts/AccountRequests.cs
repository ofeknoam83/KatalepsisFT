// Copied from Katalepsis Horizen.Ria/Features/Accounts/AccountRequests.cs at commit 9847e4f.
using System.Text.RegularExpressions;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Common;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Integration.Venues;
using KatalepsisFT.Orbit.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Features.Accounts;

public sealed record AccountInput(
    int FirmId,
    string Name,
    RiaAccountType AccountType,
    string? Custodian,
    bool DerivativesAllowed,
    bool OptionsAllowed,
    RiaAccountRestrictions? Restrictions,
    string? CashAsset,
    decimal MaxOrderUsd,
    decimal MaxDailyNotionalUsd,
    decimal? InitialPaperCashUsd
);

public sealed record GetAccountsQuery(int? FirmId) : IRequest<IRequestEvent>;

public sealed record GetAccountQuery(int Id) : IRequest<IRequestEvent>;

/// <summary>Creates an account when <see cref="Id"/> is null, else updates it.</summary>
public sealed record SaveAccountCommand(int? Id, AccountInput Input) : IRequest<IRequestEvent>;

public sealed record SubscribeAccountCommand(int AccountId, int ModelId) : IRequest<IRequestEvent>;

/// <summary>Deletes an account with all its rows (see <see cref="AccountDeletion"/>); refused while it has orders in flight.</summary>
public sealed record DeleteAccountCommand(int Id) : IRequest<IRequestEvent>;

/// <summary>Values the account now (linked wallets, else the paper ledger) and writes a position snapshot, instead of waiting for the hourly job.</summary>
public sealed record RevalueAccountCommand(int Id) : IRequest<IRequestEvent>;

internal sealed class GetAccountsQueryHandler(RiaReadModel read) : IRequestHandler<GetAccountsQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetAccountsQuery request, CancellationToken ct) =>
        new ContentEvent<List<AccountSummary>>(
            await read.AccountSummariesAsync(request.FirmId is null ? null : a => a.FirmId == request.FirmId, ct)
        );
}

internal sealed class GetAccountQueryHandler(RiaReadModel read) : IRequestHandler<GetAccountQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetAccountQuery request, CancellationToken ct) =>
        await read.AccountDetailAsync(request.Id, ct) is { } detail ? new ContentEvent<AccountDetail>(detail) : new NotFoundEvent();
}

internal sealed partial class SaveAccountCommandHandler(RiaDbContext db, RiaReadModel read, IUserAccessor user)
    : IRequestHandler<SaveAccountCommand, IRequestEvent>
{
    public const decimal MaxPaperCashUsd = 1_000_000_000m;

    public async Task<IRequestEvent> Handle(SaveAccountCommand request, CancellationToken ct)
    {
        AccountInput input = request.Input;
        if (Validate(input) is { } error)
        {
            return new InvalidEvent(error);
        }

        RiaFirm? firm = await db.Firms.FirstOrDefaultAsync(f => f.Id == input.FirmId, ct);
        if (firm is null)
        {
            return new InvalidEvent("Firm not found.");
        }

        RiaPolicy policy = RiaReadModel.SafeDeserialize<RiaPolicy>(firm.PolicyJson);
        if (input.DerivativesAllowed && !policy.DerivativesAllowed)
        {
            return new InvalidEvent("The firm's policy does not allow derivatives.");
        }

        if (input.OptionsAllowed && !policy.OptionsAllowed)
        {
            return new InvalidEvent("The firm's policy does not allow options.");
        }

        string name = input.Name.Trim();
        string cashAsset = string.IsNullOrWhiteSpace(input.CashAsset) ? "USDC" : input.CashAsset.Trim().ToUpperInvariant();
        DateTime now = DateTime.UtcNow;
        bool creating = request.Id is null;
        RiaAccount? account;
        if (creating)
        {
            account = new RiaAccount
            {
                FirmId = firm.Id,
                Stage = RiaAccountStage.Draft,
                Mode = ExecutionMode.Paper,
                IsDemo = firm.IsDemo,
                CreatedAt = now,
                CreatedByUserId = user.UserId,
            };
            db.Accounts.Add(account);
        }
        else
        {
            account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == request.Id, ct);
            if (account is null)
            {
                return new NotFoundEvent();
            }

            if (account.FirmId != input.FirmId)
            {
                return new InvalidEvent("An account cannot be moved to another firm.");
            }

            if (account.CashAsset != cashAsset && account.Stage != RiaAccountStage.Draft)
            {
                return new ConflictEvent("The cash asset can only be changed while the account is a draft.");
            }

            if (await ActiveModelNeedsAsync(account.Id, ct) is { } needs)
            {
                if (needs.Derivatives && !input.DerivativesAllowed)
                {
                    return new ConflictEvent("The subscribed model trades perps; derivatives must stay allowed.");
                }

                if (needs.Options && !input.OptionsAllowed)
                {
                    return new ConflictEvent("The subscribed model trades options; options must stay allowed.");
                }
            }

            account.UpdatedAt = now;
        }

        if (await db.Accounts.AnyAsync(a => a.FirmId == firm.Id && a.Name == name && a.Id != account.Id, ct))
        {
            return new ConflictEvent($"The firm already has an account named '{name}'.");
        }

        account.Name = name;
        account.AccountType = input.AccountType;
        account.Custodian = string.IsNullOrWhiteSpace(input.Custodian) ? null : input.Custodian.Trim();
        account.DerivativesAllowed = input.DerivativesAllowed;
        account.OptionsAllowed = input.OptionsAllowed;
        // Changed from Katalepsis, which stores new restrictions and leaves the account's proposals as they were:
        // here a change of them is treated as on the direct-index card (see DirectIndexing/RulesChange.cs).
        RiaAccountRestrictions restrictions = Normalize(input.Restrictions ?? new RiaAccountRestrictions());
        RiaAccountRestrictions stored = RiaReadModel.SafeDeserialize<RiaAccountRestrictions>(account.RestrictionsJson);
        bool rulesChange = !creating && !DirectIndexing.RulesChange.Same(stored, restrictions);
        string rulesAsRead = account.RestrictionsJson;
        restrictions.ChangedAt = rulesChange ? now : stored.ChangedAt;
        account.RestrictionsJson = RiaJson.Serialize(restrictions);
        account.CashAsset = cashAsset;
        account.MaxOrderUsd = input.MaxOrderUsd;
        account.MaxDailyNotionalUsd = input.MaxDailyNotionalUsd;

        decimal paperCash = creating ? input.InitialPaperCashUsd ?? 0m : 0m;
        string? blocker = null;
        try
        {
            await db.InTransactionAsync(
                async () =>
                {
                    if (rulesChange)
                    {
                        // The lock, the look at the account's proposals and the save are one transaction (see RulesChange.LockAsync).
                        if (!await DirectIndexing.RulesChange.LockAsync(db, account.Id, rulesAsRead, ct))
                        {
                            blocker = DirectIndexing.RulesChange.ChangedMeanwhile;
                            return;
                        }

                        (blocker, List<int> _) = await DirectIndexing.RulesChange.PrepareAsync(db, account.Id, user.UserId, ct);
                        if (blocker is not null)
                        {
                            return;
                        }
                    }

                    await db.SaveChangesAsync(ct);
                    if (paperCash > 0)
                    {
                        FundPaperAccount(account, paperCash, now);
                    }

                    RiaAudit.Add(db, creating ? "AccountCreated" : "AccountUpdated", AuditTypes.Account, account.Id, user.UserId, input);
                    await db.SaveChangesAsync(ct);
                },
                ct
            );
        }
        catch (DbUpdateConcurrencyException)
        {
            // Added here: a proposal this change would have cancelled was rejected, edited or cancelled meanwhile.
            return new ConflictEvent(RiaConcurrency.ProposalChanged);
        }

        if (blocker is not null)
        {
            return new ConflictEvent(blocker);
        }

        return new ContentEvent<AccountDetail>((await read.AccountDetailAsync(account.Id, ct))!);
    }

    internal static string? Validate(AccountInput? input)
    {
        if (input is null)
        {
            return "A request body is required.";
        }

        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 200)
        {
            return "Name is required (at most 200 characters).";
        }

        if (!Enum.IsDefined(input.AccountType))
        {
            return "Unknown account type.";
        }

        if (input.Custodian?.Length > 128)
        {
            return "Custodian is too long.";
        }

        if (!string.IsNullOrWhiteSpace(input.CashAsset) && !AssetRegex().IsMatch(input.CashAsset.Trim().ToUpperInvariant()))
        {
            return "Cash asset must be a ticker such as USDC or USDT.";
        }

        if (!string.IsNullOrWhiteSpace(input.CashAsset) && !CashAssets.UsdStablecoins.Contains(input.CashAsset.Trim()))
        {
            // The engine values the cash asset at exactly 1 USD.
            return "The cash asset must be a USD stablecoin.";
        }

        if (input.MaxOrderUsd < 0 || input.MaxDailyNotionalUsd < 0)
        {
            return "Order and daily caps cannot be negative (0 means the platform default).";
        }

        if (input.MaxOrderUsd > 0 && input.MaxDailyNotionalUsd > 0 && input.MaxDailyNotionalUsd < input.MaxOrderUsd)
        {
            return "The daily notional cap cannot be lower than the per-order cap.";
        }

        if (input.InitialPaperCashUsd is < 0 or > MaxPaperCashUsd)
        {
            return "Initial paper cash must be between 0 and 1,000,000,000 USD.";
        }

        RiaAccountRestrictions restrictions = input.Restrictions ?? new RiaAccountRestrictions();
        string? tickers =
            Common.InputRules.Tickers(restrictions.ExcludedAssets, "Excluded assets")
            ?? Common.InputRules.Tickers(restrictions.MaxWeights.Keys, "Per-asset max weights");
        if (tickers is not null)
        {
            return tickers;
        }

        if (restrictions.MaxWeights.Values.Any(w => w is < 0 or > 1))
        {
            return "Per-asset max weights must be between 0 and 1.";
        }

        return null;
    }

    private async Task<(bool Derivatives, bool Options)?> ActiveModelNeedsAsync(int accountId, CancellationToken ct)
    {
        string? json = await db
            .Subscriptions.AsNoTracking()
            .Where(s => s.AccountId == accountId && s.EndedAt == null)
            .Join(db.ModelVersions, s => s.ModelVersionId, v => v.Id, (s, v) => v.DefinitionJson)
            .FirstOrDefaultAsync(ct);
        if (json is null)
        {
            return null;
        }

        ModelDefinition d = ModelTraits.Parse(json);
        return (ModelTraits.RequiresDerivatives(d), ModelTraits.RequiresOptions(d));
    }

    private void FundPaperAccount(RiaAccount account, decimal cashUsd, DateTime now)
    {
        db.PaperHoldings.Add(
            new RiaPaperHolding
            {
                AccountId = account.Id,
                Instrument = InstrumentType.Spot,
                Symbol = account.CashAsset,
                Quantity = cashUsd,
                AverageCost = 1m,
                UpdatedAt = now,
            }
        );
        HoldingLine cash = new()
        {
            Asset = account.CashAsset,
            Instrument = "Spot",
            Symbol = account.CashAsset,
            Quantity = cashUsd,
            PriceUsd = 1m,
            ValueUsd = cashUsd,
            Weight = 1m,
        };
        db.PositionSnapshots.Add(
            new RiaPositionSnapshot
            {
                AccountId = account.Id,
                AsOf = now,
                NavUsd = cashUsd,
                HoldingsJson = RiaJson.Serialize(new List<HoldingLine> { cash }),
                Source = "Paper",
            }
        );
        account.Stage = RiaAccountStage.Funded;
    }

    private static RiaAccountRestrictions Normalize(RiaAccountRestrictions r) =>
        new()
        {
            ExcludedAssets = r.ExcludedAssets.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim().ToUpperInvariant()).Distinct().ToList(),
            MaxWeights = r
                .MaxWeights.Where(kv => !string.IsNullOrWhiteSpace(kv.Key))
                .GroupBy(kv => kv.Key.Trim().ToUpperInvariant())
                .ToDictionary(g => g.Key, g => g.Min(kv => kv.Value)),
        };

    [GeneratedRegex("^[A-Z0-9]{2,16}$")]
    private static partial Regex AssetRegex();
}

internal sealed class SubscribeAccountCommandHandler(
    RiaDbContext db,
    RiaReadModel read,
    IUserAccessor user,
    IAccountValuationService valuation,
    ILogger<SubscribeAccountCommandHandler> logger
) : IRequestHandler<SubscribeAccountCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(SubscribeAccountCommand request, CancellationToken ct)
    {
        RiaAccount? account = await db.Accounts.Include(a => a.Firm).FirstOrDefaultAsync(a => a.Id == request.AccountId, ct);
        if (account is null)
        {
            return new NotFoundEvent();
        }

        if (account.Stage == RiaAccountStage.Closed)
        {
            return new ConflictEvent("The account is closed.");
        }

        RiaModel? model = await db.Models.AsNoTracking().FirstOrDefaultAsync(m => m.Id == request.ModelId, ct);
        if (model is null)
        {
            return new InvalidEvent("Model not found.");
        }

        RiaModelVersion? version = model.CurrentVersionId is null
            ? null
            : await db.ModelVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == model.CurrentVersionId, ct);
        if (version is null || version.Status != ModelVersionStatus.Approved)
        {
            return new InvalidEvent("The model has no approved version yet.");
        }

        RiaPolicy policy = RiaReadModel.SafeDeserialize<RiaPolicy>(account.Firm!.PolicyJson);
        if (!policy.ApprovedModelCodes.Contains(model.Code, StringComparer.OrdinalIgnoreCase))
        {
            return new InvalidEvent($"Model '{model.Code}' is not on the firm's approved model list.");
        }

        ModelDefinition definition = ModelTraits.Parse(version.DefinitionJson);
        if (ModelTraits.RequiresDerivatives(definition) && !(account.DerivativesAllowed && policy.DerivativesAllowed))
        {
            return new InvalidEvent("The model trades perps; derivatives are not allowed for this account.");
        }

        if (ModelTraits.RequiresOptions(definition) && !(account.OptionsAllowed && policy.OptionsAllowed))
        {
            return new InvalidEvent("The model trades options; options are not allowed for this account.");
        }

        RiaAccountRestrictions restrictions = RiaReadModel.SafeDeserialize<RiaAccountRestrictions>(account.RestrictionsJson);
        HashSet<string> blocked = new(policy.RestrictedAssets.Concat(restrictions.ExcludedAssets), StringComparer.OrdinalIgnoreCase);
        List<string> conflicts = definition.Weights.Where(w => w.Value > 0 && blocked.Contains(w.Key)).Select(w => w.Key).ToList();
        if (conflicts.Count > 0)
        {
            return new InvalidEvent($"The model holds restricted assets: {string.Join(", ", conflicts)}.");
        }

        List<RiaSubscription> active = await db.Subscriptions.Where(s => s.AccountId == account.Id && s.EndedAt == null).ToListAsync(ct);
        if (active.Count == 1 && active[0].ModelVersionId == version.Id)
        {
            return new ContentEvent<AccountDetail>((await read.AccountDetailAsync(account.Id, ct))!);
        }

        // A proposal is built for one model: an approved or executing one keeps trading the old target, so the switch
        // waits; a pending one would trade the old model after approval, so it is cancelled.
        if (await ModeSwitch.HasExecutingProposalAsync(db, account.Id, ct))
        {
            return new ConflictEvent("A proposal of this account is approved or executing; wait for it or cancel it first.");
        }

        DateTime now = DateTime.UtcNow;
        List<RiaProposal> open = await db
            .Proposals.Where(p => p.AccountId == account.Id && (p.Status == ProposalStatus.Draft || p.Status == ProposalStatus.PendingApproval))
            .ToListAsync(ct);
        foreach (RiaProposal proposal in open)
        {
            proposal.Status = ProposalStatus.Cancelled;
            proposal.Revision++;
            proposal.Error = $"Cancelled: the account switched to model '{model.Code}'.";
            RiaAudit.Add(db, "ProposalCancelled", AuditTypes.Proposal, proposal.Id, user.UserId, new { reason = "ModelChanged", modelId = model.Id });
        }

        foreach (RiaSubscription s in active)
        {
            s.EndedAt = now;
        }

        db.Subscriptions.Add(
            new RiaSubscription
            {
                AccountId = account.Id,
                ModelId = model.Id,
                ModelVersionId = version.Id,
                StartedAt = now,
                CreatedByUserId = user.UserId,
            }
        );
        account.UpdatedAt = now;
        RiaAudit.Add(
            db,
            "Subscribed",
            AuditTypes.Account,
            account.Id,
            user.UserId,
            new { modelId = model.Id, model.Code, modelVersionId = version.Id, previous = active.Select(s => s.ModelVersionId).ToList() }
        );
        if (await RiaConcurrency.TrySaveAsync(db, ct) is { } conflict)
        {
            return conflict; // a proposal was approved while the switch ran: nothing changed, retry after deciding on it
        }

        // Drift is read from the latest snapshot: value the account against the new target now, not at the next hourly run.
        await WalletValuation.TryValueAsync(valuation, account.Id, logger, ct);
        return new ContentEvent<AccountDetail>((await read.AccountDetailAsync(account.Id, ct))!);
    }
}

internal sealed class DeleteAccountCommandHandler(RiaDbContext db, IUserAccessor user) : IRequestHandler<DeleteAccountCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(DeleteAccountCommand request, CancellationToken ct)
    {
        RiaAccount? account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == request.Id, ct);
        if (account is null)
        {
            return new NotFoundEvent();
        }

        IRequestEvent? refused = null;
        await db.InTransactionAsync(
            async () =>
            {
                int[] accountIds = [account.Id];
                if (await AccountDeletion.BlockerAsync(db, accountIds, ct) is { } blocker)
                {
                    refused = new ConflictEvent(blocker);
                    return;
                }

                await AccountDeletion.DeleteAccountsAsync(db, accountIds, ct);
                RiaAudit.Add(db, "AccountDeleted", AuditTypes.Account, account.Id, user.UserId, new { account.Name, account.FirmId, account.Mode });
                await db.SaveChangesAsync(ct);
            },
            ct
        );
        return refused ?? new NoContentEvent();
    }
}

internal sealed class RevalueAccountCommandHandler(RiaDbContext db, IAccountValuationService valuation, RiaReadModel read, ILogger<RevalueAccountCommandHandler> logger)
    : IRequestHandler<RevalueAccountCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(RevalueAccountCommand request, CancellationToken ct)
    {
        RiaAccount? account = await db.Accounts.AsNoTracking().Include(a => a.Wallets).FirstOrDefaultAsync(a => a.Id == request.Id, ct);
        if (account is null)
        {
            return new NotFoundEvent();
        }

        // Changed from Katalepsis, which refuses example accounts here: they stand on real prices in this system.
        if (account.Stage == RiaAccountStage.Closed)
        {
            return new ConflictEvent("The account is closed.");
        }

        RiaPositionSnapshot? snapshot;
        try
        {
            snapshot = await valuation.ValueAccountAsync(account.Id, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HoldingsSourceException)
        {
            // Only module-authored messages (wallet missing, wrong venue kind, connection refused, mixed venues) are shown;
            // anything that may carry a venue or market-data response body stays in the logs.
            logger.LogWarning(ex, "RIA: on-demand valuation of account {AccountId} refused.", account.Id);
            return new ConflictEvent($"Valuation failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RIA: on-demand valuation of account {AccountId} failed.", account.Id);
            return new ConflictEvent("The venue could not be read; the details are in the server logs.");
        }

        if (snapshot is null)
        {
            return new ConflictEvent("Valuation skipped: a held asset has no price yet (the server log names it). Try again in a moment.");
        }

        return new ContentEvent<AccountDetail>((await read.AccountDetailAsync(account.Id, ct))!);
    }
}
