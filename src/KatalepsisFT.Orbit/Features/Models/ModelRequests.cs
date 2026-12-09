// Copied from Katalepsis Horizen.Ria/Features/Models/ModelRequests.cs at commit 9847e4f.
using System.Text.RegularExpressions;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Demo;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Features.Models;

public sealed record CreateModelInput(string Code, string Name, ModelKind Kind, string? Description, ModelDefinition? Definition);

public sealed record GetModelsQuery(ModelKind? Kind) : IRequest<IRequestEvent>;

public sealed record GetModelQuery(int Id) : IRequest<IRequestEvent>;

public sealed record CreateModelCommand(CreateModelInput Input) : IRequest<IRequestEvent>;

public sealed record CreateModelVersionCommand(int ModelId, ModelDefinition? Definition, string? ChangeNote) : IRequest<IRequestEvent>;

public enum VersionAction
{
    Submit,
    Approve,
    Reject,
}

/// <summary>Draft → PendingApproval (submit) → Approved after one Admin approval, or Retired when rejected.</summary>
public sealed record DecideModelVersionCommand(int ModelId, int VersionId, VersionAction Action, string? Comment) : IRequest<IRequestEvent>;

public sealed record GetModelPreviewQuery(int Id) : IRequest<IRequestEvent>;

public sealed record SyncCatalogueCommand : IRequest<IRequestEvent>;

internal sealed class GetModelsQueryHandler(RiaReadModel read) : IRequestHandler<GetModelsQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetModelsQuery request, CancellationToken ct) =>
        request.Kind is { } kind && !Enum.IsDefined(kind)
            ? new InvalidEvent("Unknown model kind.")
            : new ContentEvent<List<ModelSummary>>(await read.ModelSummariesAsync(request.Kind, ct));
}

internal sealed class GetModelQueryHandler(RiaReadModel read) : IRequestHandler<GetModelQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetModelQuery request, CancellationToken ct) =>
        await read.ModelDetailAsync(request.Id, ct) is { } detail ? new ContentEvent<ModelDetail>(detail) : new NotFoundEvent();
}

internal static class ModelVersions
{
    public static RiaModelVersion New(int version, ModelDefinition definition, string? changeNote, int userId, DateTime now)
    {
        string json = RiaJson.Serialize(definition);
        return new RiaModelVersion
        {
            Version = version,
            Status = ModelVersionStatus.Draft,
            DefinitionJson = json,
            DefinitionHash = DefinitionHash.Compute(json),
            ChangeNote = changeNote,
            CreatedAt = now,
            CreatedByUserId = userId,
        };
    }

    public static async Task<string?> BaseModelErrorAsync(RiaDbContext db, ModelDefinition definition, string ownCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(definition.BaseModelCode))
        {
            return null;
        }

        if (string.Equals(definition.BaseModelCode, ownCode, StringComparison.OrdinalIgnoreCase))
        {
            return "A model cannot use itself as its base model.";
        }

        return await db.Models.AnyAsync(m => m.Code == definition.BaseModelCode, ct)
            ? null
            : $"Base model '{definition.BaseModelCode}' does not exist.";
    }
}

internal sealed partial class CreateModelCommandHandler(RiaDbContext db, RiaReadModel read, IUserAccessor user)
    : IRequestHandler<CreateModelCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(CreateModelCommand request, CancellationToken ct)
    {
        CreateModelInput? input = request.Input;
        if (input is null)
        {
            return new InvalidEvent("A request body is required.");
        }

        string code = (input.Code ?? string.Empty).Trim().ToLowerInvariant();
        if (!CodeRegex().IsMatch(code))
        {
            return new InvalidEvent("Code must be a slug: lowercase letters, digits and dashes (2-64 characters).");
        }

        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 200)
        {
            return new InvalidEvent("Name is required (at most 200 characters).");
        }

        if (input.Description?.Length > 2000)
        {
            return new InvalidEvent("Description is too long (at most 2000 characters).");
        }

        if (!Enum.IsDefined(input.Kind))
        {
            return new InvalidEvent("Unknown model kind.");
        }

        (ModelDefinition? definition, string? error) = DefinitionValidator.Prepare(input.Definition);
        if (error is not null)
        {
            return new InvalidEvent(error);
        }

        if (await ModelVersions.BaseModelErrorAsync(db, definition!, code, ct) is { } baseError)
        {
            return new InvalidEvent(baseError);
        }

        if (await db.Models.AnyAsync(m => m.Code == code, ct))
        {
            return new ConflictEvent($"A model with code '{code}' already exists.");
        }

        DateTime now = DateTime.UtcNow;
        var model = new RiaModel
        {
            Code = code,
            Name = input.Name.Trim(),
            Kind = input.Kind,
            Description = input.Description?.Trim() ?? string.Empty,
            IsSystem = false,
            CreatedAt = now,
            CreatedByUserId = user.UserId,
        };
        RiaModelVersion version = ModelVersions.New(1, definition!, "Initial version", user.UserId, now);
        model.Versions.Add(version);
        db.Models.Add(model);
        await db.InTransactionAsync(
            async () =>
            {
                await db.SaveChangesAsync(ct);
                RiaAudit.Add(db, "ModelCreated", AuditTypes.Model, model.Id, user.UserId, new { model.Code, versionId = version.Id, version.DefinitionHash });
                await db.SaveChangesAsync(ct);
            },
            ct
        );
        return new ContentEvent<ModelDetail>((await read.ModelDetailAsync(model.Id, ct))!);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,63}$")]
    private static partial Regex CodeRegex();
}

internal sealed class CreateModelVersionCommandHandler(RiaDbContext db, RiaReadModel read, IUserAccessor user)
    : IRequestHandler<CreateModelVersionCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(CreateModelVersionCommand request, CancellationToken ct)
    {
        (ModelDefinition? definition, string? error) = DefinitionValidator.Prepare(request.Definition);
        if (error is not null)
        {
            return new InvalidEvent(error);
        }

        if (request.ChangeNote?.Length > 1000)
        {
            return new InvalidEvent("Change note is too long (at most 1000 characters).");
        }

        RiaModel? model = await db.Models.Include(m => m.Versions).FirstOrDefaultAsync(m => m.Id == request.ModelId, ct);
        if (model is null)
        {
            return new NotFoundEvent();
        }

        if (await ModelVersions.BaseModelErrorAsync(db, definition!, model.Code, ct) is { } baseError)
        {
            return new InvalidEvent(baseError);
        }

        if (model.Versions.Any(v => v.Status is ModelVersionStatus.Draft or ModelVersionStatus.PendingApproval))
        {
            return new ConflictEvent("The model already has a draft or pending version; finish or reject it first.");
        }

        int next = model.Versions.Select(v => v.Version).DefaultIfEmpty(0).Max() + 1;
        RiaModelVersion version = ModelVersions.New(next, definition!, request.ChangeNote?.Trim(), user.UserId, DateTime.UtcNow);
        model.Versions.Add(version);
        await db.InTransactionAsync(
            async () =>
            {
                await db.SaveChangesAsync(ct);
                RiaAudit.Add(db, "ModelVersionCreated", AuditTypes.ModelVersion, version.Id, user.UserId, new { modelId = model.Id, version.Version, version.DefinitionHash });
                await db.SaveChangesAsync(ct);
            },
            ct
        );
        return new ContentEvent<ModelDetail>((await read.ModelDetailAsync(model.Id, ct))!);
    }
}

internal sealed class DecideModelVersionCommandHandler(RiaDbContext db, RiaReadModel read, IUserAccessor user)
    : IRequestHandler<DecideModelVersionCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(DecideModelVersionCommand request, CancellationToken ct)
    {
        if (request.Comment?.Length > 1000)
        {
            return new InvalidEvent("Comment is too long (at most 1000 characters).");
        }

        RiaModel? model = await db.Models.Include(m => m.Versions).FirstOrDefaultAsync(m => m.Id == request.ModelId, ct);
        RiaModelVersion? version = model?.Versions.FirstOrDefault(v => v.Id == request.VersionId);
        if (model is null || version is null)
        {
            return new NotFoundEvent();
        }

        if (!user.User.IsInRole(Roles.Admin))
        {
            return new ForbidEvent("Only Admins can submit, approve or reject model versions.");
        }

        IRequestEvent? outcome = request.Action switch
        {
            VersionAction.Submit => Submit(version, request.Comment),
            VersionAction.Approve => await ApproveAsync(model, version, request.Comment, ct),
            VersionAction.Reject => await RejectAsync(version, request.Comment, ct),
            _ => new InvalidEvent("Unknown action."),
        };
        if (outcome is not null)
        {
            return outcome;
        }

        await db.SaveChangesAsync(ct);
        return new ContentEvent<ModelDetail>((await read.ModelDetailAsync(model.Id, ct))!);
    }

    private IRequestEvent? Submit(RiaModelVersion version, string? comment)
    {
        if (version.Status != ModelVersionStatus.Draft)
        {
            return new ConflictEvent($"Only draft versions can be submitted (this one is {version.Status}).");
        }

        version.Status = ModelVersionStatus.PendingApproval;
        RiaAudit.Add(db, "ModelVersionSubmitted", AuditTypes.ModelVersion, version.Id, user.UserId, new { comment });
        return null;
    }

    private async Task<IRequestEvent?> ApproveAsync(RiaModel model, RiaModelVersion version, string? comment, CancellationToken ct)
    {
        if (version.Status != ModelVersionStatus.PendingApproval)
        {
            return new ConflictEvent($"Only submitted versions can be approved (this one is {version.Status}).");
        }

        List<RiaApproval> existing = await db
            .Approvals.Where(a => a.Subject == ApprovalSubject.ModelVersion && a.SubjectId == version.Id)
            .ToListAsync(ct);
        if (existing.Any(a => a.UserId == user.UserId))
        {
            return new ConflictEvent("You have already approved this version.");
        }

        DateTime now = DateTime.UtcNow;
        var approval = new RiaApproval
        {
            Subject = ApprovalSubject.ModelVersion,
            SubjectId = version.Id,
            UserId = user.UserId,
            UserName = user.UserName,
            Decision = ApprovalDecision.Approved,
            Comment = comment,
            CreatedAt = now,
        };
        db.Approvals.Add(approval);
        int count = ApprovalRules.CountApprovals(existing.Append(approval));
        RiaAudit.Add(db, "ModelVersionApprovalRecorded", AuditTypes.ModelVersion, version.Id, user.UserId, new { count, comment });
        if (count >= ApprovalRules.ModelVersionApprovals)
        {
            foreach (RiaModelVersion previous in model.Versions.Where(v => v.Id != version.Id && v.Status == ModelVersionStatus.Approved))
            {
                previous.Status = ModelVersionStatus.Retired;
                RiaAudit.Add(db, "ModelVersionRetired", AuditTypes.ModelVersion, previous.Id, user.UserId, new { replacedBy = version.Id });
            }

            version.Status = ModelVersionStatus.Approved;
            version.ApprovedAt = now;
            model.CurrentVersionId = version.Id;
            RiaAudit.Add(db, "ModelVersionApproved", AuditTypes.ModelVersion, version.Id, user.UserId, new { modelId = model.Id, version.Version, version.DefinitionHash });
        }

        return null;
    }

    private async Task<IRequestEvent?> RejectAsync(RiaModelVersion version, string? comment, CancellationToken ct)
    {
        if (version.Status != ModelVersionStatus.PendingApproval)
        {
            return new ConflictEvent($"Only submitted versions can be rejected (this one is {version.Status}).");
        }

        if (await db.Approvals.AnyAsync(a => a.Subject == ApprovalSubject.ModelVersion && a.SubjectId == version.Id && a.UserId == user.UserId, ct))
        {
            return new ConflictEvent("You have already decided on this version.");
        }

        db.Approvals.Add(
            new RiaApproval
            {
                Subject = ApprovalSubject.ModelVersion,
                SubjectId = version.Id,
                UserId = user.UserId,
                UserName = user.UserName,
                Decision = ApprovalDecision.Rejected,
                Comment = comment,
                CreatedAt = DateTime.UtcNow,
            }
        );

        // A rejected version never becomes current; it is retired so a corrected version can be created.
        version.Status = ModelVersionStatus.Retired;
        RiaAudit.Add(db, "ModelVersionRejected", AuditTypes.ModelVersion, version.Id, user.UserId, new { comment });
        return null;
    }
}

internal sealed class GetModelPreviewQueryHandler(
    RiaDbContext db,
    ITargetEngine engine,
    IMarketSnapshotProvider market,
    ILogger<GetModelPreviewQueryHandler> logger
) : IRequestHandler<GetModelPreviewQuery, IRequestEvent>
{
    /// <summary>Notional NAV of the illustrative account the preview is computed for.</summary>
    public const decimal PreviewNavUsd = 1_000_000m;

    public async Task<IRequestEvent> Handle(GetModelPreviewQuery request, CancellationToken ct)
    {
        RiaModel? model = await db.Models.AsNoTracking().Include(m => m.Versions).FirstOrDefaultAsync(m => m.Id == request.Id, ct);
        if (model is null)
        {
            return new NotFoundEvent();
        }

        ModelDefinition definition = ModelTraits.Parse(RiaReadModel.DisplayVersion(model)?.DefinitionJson);
        Dictionary<string, ModelDefinition> bases = await LoadBaseDefinitionsAsync(definition, ct);
        MarketSnapshot snapshot;
        TargetPortfolio target;
        try
        {
            snapshot = await market.GetAsync(definition, ct);
            var account = new AccountState { NavUsd = PreviewNavUsd, PeakNavUsd = PreviewNavUsd };
            target = engine.Calculate(definition, snapshot, account, code => bases.GetValueOrDefault(code));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "RIA model preview failed for model {ModelId}", model.Id);
            return new ConflictEvent("The preview is unavailable right now (market data or engine error); try again later.");
        }

        return new ContentEvent<ModelPreviewDto>(
            new ModelPreviewDto(snapshot.AsOf, target.SpotWeights, target.PerpWeights, target.OptionLegs, target.Explanation, target.RebalanceDue)
        );
    }

    /// <summary>Current definitions of the base models an overlay chain refers to (resolved up front, the engine is synchronous).</summary>
    private async Task<Dictionary<string, ModelDefinition>> LoadBaseDefinitionsAsync(ModelDefinition definition, CancellationToken ct)
    {
        var result = new Dictionary<string, ModelDefinition>(StringComparer.OrdinalIgnoreCase);
        string? code = definition.BaseModelCode;
        while (!string.IsNullOrWhiteSpace(code) && !result.ContainsKey(code) && result.Count < 8)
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
            result[code] = baseDefinition;
            code = baseDefinition.BaseModelCode;
        }

        return result;
    }
}

internal sealed class SyncCatalogueCommandHandler(CatalogueSync sync, IUserAccessor user) : IRequestHandler<SyncCatalogueCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(SyncCatalogueCommand request, CancellationToken ct) =>
        new ContentEvent<CatalogueSyncResultDto>(await sync.SyncAsync(user.UserId, ct));
}
