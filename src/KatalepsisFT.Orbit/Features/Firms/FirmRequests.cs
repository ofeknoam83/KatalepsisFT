// Copied from Katalepsis Horizen.Ria/Features/Firms/FirmRequests.cs at commit 9847e4f.
using System.Text.RegularExpressions;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Features.Firms;

public sealed record FirmInput(
    string Name,
    string? LegalName,
    string? CrdNumber,
    string? ContactName,
    string? ContactEmail,
    decimal PlatformFeeBps,
    RiaFirmStatus Status,
    RiaPolicy? Policy
);

public sealed record GetFirmsQuery : IRequest<IRequestEvent>;

public sealed record GetFirmQuery(int Id) : IRequest<IRequestEvent>;

/// <summary>Creates a firm when <see cref="Id"/> is null, else updates it.</summary>
public sealed record SaveFirmCommand(int? Id, FirmInput Input) : IRequest<IRequestEvent>;

/// <summary>Deletes a firm and all its accounts (see <see cref="AccountDeletion"/>); refused while an account has orders in flight.</summary>
public sealed record DeleteFirmCommand(int Id) : IRequest<IRequestEvent>;

internal sealed class GetFirmsQueryHandler(RiaReadModel read) : IRequestHandler<GetFirmsQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetFirmsQuery request, CancellationToken ct) =>
        new ContentEvent<List<FirmSummary>>(await read.FirmSummariesAsync(ct));
}

internal sealed class GetFirmQueryHandler(RiaReadModel read) : IRequestHandler<GetFirmQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetFirmQuery request, CancellationToken ct) =>
        await read.FirmDetailAsync(request.Id, ct) is { } detail ? new ContentEvent<FirmDetail>(detail) : new NotFoundEvent();
}

internal sealed partial class SaveFirmCommandHandler(RiaDbContext db, RiaReadModel read, IUserAccessor user)
    : IRequestHandler<SaveFirmCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(SaveFirmCommand request, CancellationToken ct)
    {
        FirmInput input = request.Input;
        if (Validate(input) is { } error)
        {
            return new InvalidEvent(error);
        }

        RiaFirm? firm;
        DateTime now = DateTime.UtcNow;
        if (request.Id is null)
        {
            firm = new RiaFirm { CreatedAt = now, CreatedByUserId = user.UserId };
            db.Firms.Add(firm);
        }
        else
        {
            firm = await db.Firms.FirstOrDefaultAsync(f => f.Id == request.Id, ct);
            if (firm is null)
            {
                return new NotFoundEvent();
            }

            firm.UpdatedAt = now;
        }

        string name = input.Name.Trim();
        if (await db.Firms.AnyAsync(f => f.Name == name && f.Id != firm.Id, ct))
        {
            return new ConflictEvent($"A firm named '{name}' already exists.");
        }

        firm.Name = name;
        firm.LegalName = Clean(input.LegalName);
        firm.CrdNumber = Clean(input.CrdNumber);
        firm.ContactName = Clean(input.ContactName);
        firm.ContactEmail = Clean(input.ContactEmail);
        firm.PlatformFeeBps = input.PlatformFeeBps;
        firm.Status = input.Status;
        firm.PolicyJson = RiaJson.Serialize(Normalize(input.Policy ?? new RiaPolicy()));
        await db.InTransactionAsync(
            async () =>
            {
                await db.SaveChangesAsync(ct);
                RiaAudit.Add(db, request.Id is null ? "FirmCreated" : "FirmUpdated", AuditTypes.Firm, firm.Id, user.UserId, input);
                await db.SaveChangesAsync(ct);
            },
            ct
        );

        return new ContentEvent<FirmDetail>((await read.FirmDetailAsync(firm.Id, ct))!);
    }

    internal static string? Validate(FirmInput? input)
    {
        if (input is null)
        {
            return "A request body is required.";
        }

        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 200)
        {
            return "Name is required (at most 200 characters).";
        }

        if (input.LegalName?.Length > 256 || input.CrdNumber?.Length > 32 || input.ContactName?.Length > 200)
        {
            return "Legal name, CRD number or contact name is too long.";
        }

        if (!string.IsNullOrWhiteSpace(input.ContactEmail) && (input.ContactEmail.Length > 256 || !EmailRegex().IsMatch(input.ContactEmail.Trim())))
        {
            return "Contact email is not a valid address.";
        }

        if (input.PlatformFeeBps is < 0 or > 500)
        {
            return "Platform fee must be between 0 and 500 bps.";
        }

        if (!Enum.IsDefined(input.Status))
        {
            return "Unknown firm status.";
        }

        RiaPolicy policy = input.Policy ?? new RiaPolicy();
        string? tickers = Common.InputRules.Tickers(policy.RestrictedAssets, "Restricted assets");
        if (tickers is not null)
        {
            return tickers;
        }

        if (policy.ApprovedModelCodes.Count > Common.InputRules.MaxListSize || policy.ApprovedModelCodes.Any(c => c?.Length > 64))
        {
            return $"Approved models: at most {Common.InputRules.MaxListSize} codes of at most 64 characters.";
        }

        if (policy.MaxWeightPerAsset is <= 0 or > 1)
        {
            return "Policy max weight per asset must be in (0, 1].";
        }

        if (policy.MaxOrderUsdWithoutRiaApproval < 0)
        {
            return "Policy order threshold cannot be negative.";
        }

        return null;
    }

    private static RiaPolicy Normalize(RiaPolicy policy) =>
        new()
        {
            ApprovedModelCodes = policy.ApprovedModelCodes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct().ToList(),
            RestrictedAssets = policy.RestrictedAssets.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim().ToUpperInvariant()).Distinct().ToList(),
            MaxWeightPerAsset = policy.MaxWeightPerAsset,
            MaxOrderUsdWithoutRiaApproval = policy.MaxOrderUsdWithoutRiaApproval,
            DerivativesAllowed = policy.DerivativesAllowed,
            OptionsAllowed = policy.OptionsAllowed,
        };

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailRegex();
}

internal sealed class DeleteFirmCommandHandler(RiaDbContext db, IUserAccessor user) : IRequestHandler<DeleteFirmCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(DeleteFirmCommand request, CancellationToken ct)
    {
        RiaFirm? firm = await db.Firms.AsNoTracking().FirstOrDefaultAsync(f => f.Id == request.Id, ct);
        if (firm is null)
        {
            return new NotFoundEvent();
        }

        IRequestEvent? refused = null;
        await db.InTransactionAsync(
            async () =>
            {
                List<int> accountIds = await db.Accounts.Where(a => a.FirmId == firm.Id).Select(a => a.Id).ToListAsync(ct);
                if (await AccountDeletion.BlockerAsync(db, accountIds, ct) is { } blocker)
                {
                    refused = new ConflictEvent(blocker);
                    return;
                }

                await AccountDeletion.DeleteAccountsAsync(db, accountIds, ct);
                await db.Firms.Where(f => f.Id == firm.Id).ExecuteDeleteAsync(ct);
                RiaAudit.Add(db, "FirmDeleted", AuditTypes.Firm, firm.Id, user.UserId, new { firm.Name, accounts = accountIds.Count });
                await db.SaveChangesAsync(ct);
            },
            ct
        );
        return refused ?? new NoContentEvent();
    }
}
