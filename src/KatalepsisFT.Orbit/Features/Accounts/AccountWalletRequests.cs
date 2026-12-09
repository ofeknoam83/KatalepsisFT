// Copied from Katalepsis Horizen.Ria/Features/Accounts/AccountWalletRequests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Integration;
using KatalepsisFT.Orbit.Integration.Wallets;
using KatalepsisFT.Orbit.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Features.Accounts;

public sealed record GetAvailableWalletsQuery(WalletRole? Role) : IRequest<IRequestEvent>;

public sealed record LinkWalletCommand(int AccountId, int WalletId, WalletRole Role) : IRequest<IRequestEvent>;

public sealed record UnlinkWalletCommand(int AccountId, int LinkId) : IRequest<IRequestEvent>;

internal static class WalletRules
{
    /// <summary>Testnet accounts use test venues only; Live accounts never use them; demo accounts only ever use test venues.</summary>
    public static string? ModeMismatch(RiaAccount account, int marketCode)
    {
        bool testnet = VenueCapabilities.IsTestnet(marketCode);
        if (account.IsDemo && !testnet)
        {
            return "Demo accounts can only be linked to testnet or demo venues.";
        }

        return account.Mode switch
        {
            ExecutionMode.Testnet when !testnet => "A Testnet account can only use testnet or demo venues.",
            ExecutionMode.Live when testnet => "A Live account cannot use testnet or demo venues.",
            _ => null,
        };
    }

    public static Task<bool> HasActiveWalletAsync(RiaDbContext db, int accountId, bool testnet, CancellationToken ct) =>
        HasActiveWalletAsync(db, accountId, testnet, excludeLinkId: null, ct);

    public static async Task<bool> HasActiveWalletAsync(
        RiaDbContext db,
        int accountId,
        bool testnet,
        int? excludeLinkId,
        CancellationToken ct
    )
    {
        List<int> codes = await db
            .AccountWallets.AsNoTracking()
            .Where(w => w.AccountId == accountId && w.IsActive && w.Id != excludeLinkId)
            .Select(w => w.MarketCode)
            .ToListAsync(ct);
        return codes.Any(c => VenueCapabilities.IsTestnet(c) == testnet);
    }
}

internal sealed class GetAvailableWalletsQueryHandler(RiaDbContext db, IExistingWalletReader wallets)
    : IRequestHandler<GetAvailableWalletsQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetAvailableWalletsQuery request, CancellationToken ct)
    {
        if (request.Role is { } role && !Enum.IsDefined(role))
        {
            return new InvalidEvent("Unknown wallet role.");
        }

        IReadOnlyList<int> codes = request.Role is { } r
            ? VenueCapabilities.MarketCodesFor(r)
            : Enum.GetValues<WalletRole>().SelectMany(VenueCapabilities.MarketCodesFor).Distinct().ToList();
        IReadOnlyList<ExistingWalletInfo> list = await wallets.ListAsync(codes, ct);

        List<int> walletIds = list.Select(w => w.Id).ToList();
        Dictionary<int, int> linked = (
            await db
                .AccountWallets.AsNoTracking()
                .Where(w => w.IsActive && walletIds.Contains(w.WalletId))
                .Select(w => new { w.WalletId, w.AccountId })
                .ToListAsync(ct)
        )
            .GroupBy(w => w.WalletId)
            .ToDictionary(g => g.Key, g => g.First().AccountId);

        var result = new List<AvailableWalletDto>(list.Count);
        foreach (ExistingWalletInfo w in list.Where(w => !w.IsDeleted))
        {
            VenueCapability caps = VenueCapabilities.For(w.MarketCode);
            string? inUse = await wallets.GetActiveUsageAsync(w.Id, ct);
            result.Add(
                new AvailableWalletDto(
                    w.Id,
                    w.Name,
                    w.MarketCode,
                    w.MarketName,
                    w.WalletType,
                    inUse,
                    linked.TryGetValue(w.Id, out int accountId) ? accountId : null,
                    caps.SupportsSpot,
                    caps.SupportsPerp,
                    caps.SupportsOptions,
                    caps.IsTestnet
                )
            );
        }

        return new ContentEvent<List<AvailableWalletDto>>(result);
    }
}

internal sealed class LinkWalletCommandHandler(
    RiaDbContext db,
    IExistingWalletReader wallets,
    IUserAccessor user,
    IAccountValuationService valuation,
    ILogger<LinkWalletCommandHandler> logger
) : IRequestHandler<LinkWalletCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(LinkWalletCommand request, CancellationToken ct)
    {
        if (!Enum.IsDefined(request.Role))
        {
            return new InvalidEvent("Unknown wallet role.");
        }

        RiaAccount? account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == request.AccountId, ct);
        if (account is null)
        {
            return new NotFoundEvent();
        }

        if (account.Stage == RiaAccountStage.Closed)
        {
            return new ConflictEvent("The account is closed.");
        }

        ExistingWalletInfo? wallet = await wallets.GetAsync(request.WalletId, ct);
        if (wallet is null || wallet.IsDeleted || wallet.MarketCode is null)
        {
            return new InvalidEvent("Wallet not found, deleted, or not an exchange wallet.");
        }

        if (!VenueCapabilities.For(wallet.MarketCode).Supports(request.Role))
        {
            return new InvalidEvent($"{wallet.MarketName} does not support the {request.Role} role.");
        }

        if (WalletRules.ModeMismatch(account, wallet.MarketCode.Value) is { } mismatch)
        {
            return new InvalidEvent(mismatch);
        }

        if (await wallets.GetActiveUsageAsync(wallet.Id, ct) is { } usage)
        {
            return new ConflictEvent($"The wallet is in use in the existing system ({usage}).");
        }

        if (await db.AccountWallets.AnyAsync(w => w.WalletId == wallet.Id && w.IsActive, ct))
        {
            return new ConflictEvent("The wallet is already linked to an SMA.");
        }

        if (await db.AccountWallets.AnyAsync(w => w.AccountId == account.Id && w.Role == request.Role && w.IsActive, ct))
        {
            return new ConflictEvent($"The account already has an active {request.Role} wallet; unlink it first.");
        }

        // Linking a wallet ends paper trading (the funds become the venue's): nothing may be executing, and open Paper proposals are cancelled.
        List<RiaProposal> paperProposals = account.Mode == ExecutionMode.Paper
            ? await db
                .Proposals.Where(p =>
                    p.AccountId == account.Id
                    && (
                        p.Status == ProposalStatus.Draft
                        || p.Status == ProposalStatus.PendingApproval
                        || p.Status == ProposalStatus.Approved
                        || p.Status == ProposalStatus.Executing
                    )
                )
                .ToListAsync(ct)
            : [];
        if (paperProposals.Any(p => p.Status is ProposalStatus.Approved or ProposalStatus.Executing))
        {
            return new ConflictEvent("A Paper proposal of this account is approved or executing; wait for it or cancel it first.");
        }

        foreach (RiaProposal proposal in paperProposals)
        {
            proposal.Status = ProposalStatus.Cancelled;
            proposal.Revision++;
            proposal.Error = "Cancelled: a wallet was linked, so the account is valued on the venue and paper trading ended.";
            RiaAudit.Add(db, "ProposalCancelled", AuditTypes.Proposal, proposal.Id, user.UserId, new { reason = "WalletLinked", walletId = wallet.Id });
        }

        var link = new RiaAccountWallet
        {
            AccountId = account.Id,
            WalletId = wallet.Id,
            MarketCode = wallet.MarketCode.Value,
            WalletName = wallet.Name,
            Role = request.Role,
            IsActive = true,
            LinkedAt = DateTime.UtcNow,
            LinkedByUserId = user.UserId,
        };
        db.AccountWallets.Add(link);
        if (account.Stage is RiaAccountStage.Draft or RiaAccountStage.Docs)
        {
            account.Stage = RiaAccountStage.Connected;
        }

        try
        {
            await db.InTransactionAsync(
                async () =>
                {
                    await db.SaveChangesAsync(ct);
                    RiaAudit.Add(
                        db,
                        "WalletLinked",
                        AuditTypes.Account,
                        account.Id,
                        user.UserId,
                        new { linkId = link.Id, walletId = wallet.Id, marketCode = wallet.MarketCode, role = request.Role }
                    );
                    await db.SaveChangesAsync(ct);
                },
                ct
            );
        }
        catch (DbUpdateConcurrencyException)
        {
            return new ConflictEvent(RiaConcurrency.ProposalChanged); // a Paper proposal was approved while the link ran
        }

        await WalletValuation.TryValueAsync(valuation, account.Id, logger, ct);
        return new ContentEvent<AccountWalletDto>(RiaReadModel.ToDto(link));
    }
}

/// <summary>After a wallet link or unlink the funds shown should change at once, not at the next hourly run. Failures only log.</summary>
internal static class WalletValuation
{
    public static async Task TryValueAsync(IAccountValuationService valuation, int accountId, ILogger logger, CancellationToken ct)
    {
        try
        {
            await valuation.ValueAccountAsync(accountId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "RIA: valuation of account {AccountId} after a wallet change failed; the hourly job will retry.", accountId);
        }
    }
}

internal sealed class UnlinkWalletCommandHandler(RiaDbContext db, IUserAccessor user, IAccountValuationService valuation, ILogger<UnlinkWalletCommandHandler> logger)
    : IRequestHandler<UnlinkWalletCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(UnlinkWalletCommand request, CancellationToken ct)
    {
        RiaAccountWallet? link = await db
            .AccountWallets.Include(w => w.Account)
            .FirstOrDefaultAsync(w => w.Id == request.LinkId && w.AccountId == request.AccountId, ct);
        if (link is null)
        {
            return new NotFoundEvent();
        }

        if (!link.IsActive)
        {
            return new NoContentEvent();
        }

        RiaAccount account = link.Account!;
        bool busy = await db.Proposals.AnyAsync(
            p => p.AccountId == account.Id && (p.Status == ProposalStatus.Approved || p.Status == ProposalStatus.Executing),
            ct
        );
        if (busy)
        {
            return new ConflictEvent("The account has a proposal being executed; wait for it or cancel it first.");
        }

        if (account.Mode != ExecutionMode.Paper)
        {
            bool testnet = account.Mode == ExecutionMode.Testnet;
            if (!await WalletRules.HasActiveWalletAsync(db, account.Id, testnet, link.Id, ct))
            {
                return new ConflictEvent($"This is the account's last {account.Mode} wallet; switch the account to Paper first.");
            }
        }

        link.IsActive = false;
        RiaAudit.Add(db, "WalletUnlinked", AuditTypes.Account, account.Id, user.UserId, new { linkId = link.Id, walletId = link.WalletId });
        await db.SaveChangesAsync(ct);
        await WalletValuation.TryValueAsync(valuation, account.Id, logger, ct);
        return new NoContentEvent();
    }
}
