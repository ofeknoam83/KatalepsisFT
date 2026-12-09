// Copied from Katalepsis Horizen.Ria/Demo/CatalogueSync.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Demo;

/// <summary>
/// Upserts every <see cref="IModelCatalogue"/> model (design §6): a new code becomes a system model with version 1, Approved,
/// created by user 0 with the change note "Platform catalogue". A changed catalogue definition becomes a new approved
/// catalogue version (the previous one is retired), but only while the model is still governed by the catalogue:
/// once an Admin has approved their own version, or has one in progress, the definition is left alone.
/// Models with the same code that were not created by the catalogue are never touched.
/// </summary>
public sealed class CatalogueSync(RiaDbContext db, IModelCatalogue catalogue)
{
    public const int CatalogueUserId = 0;
    public const string ChangeNote = "Platform catalogue";

    public async Task<CatalogueSyncResultDto> SyncAsync(int triggeredByUserId, CancellationToken ct)
    {
        IReadOnlyList<CatalogueModel> models = catalogue.GetModels();
        List<string> codes = models.Select(m => m.Code).ToList();
        Dictionary<string, RiaModel> existing = await db
            .Models.Include(m => m.Versions)
            .Where(m => codes.Contains(m.Code))
            .ToDictionaryAsync(m => m.Code, StringComparer.OrdinalIgnoreCase, ct);

        DateTime now = DateTime.UtcNow;
        int created = 0, updated = 0, unchanged = 0;
        var newVersions = new List<(RiaModel Model, RiaModelVersion Version, string Audit)>();
        foreach (CatalogueModel cm in models.GroupBy(m => m.Code, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
        {
            string json = RiaJson.Serialize(cm.Definition);
            string hash = DefinitionHash.Compute(json);
            if (!existing.TryGetValue(cm.Code, out RiaModel? model))
            {
                model = new RiaModel
                {
                    Code = cm.Code,
                    Name = cm.Name,
                    Kind = cm.Kind,
                    Description = cm.Description,
                    IsSystem = true,
                    CreatedAt = now,
                    CreatedByUserId = CatalogueUserId,
                };
                RiaModelVersion version = ApprovedVersion(1, json, hash, now);
                model.Versions.Add(version);
                db.Models.Add(model);
                newVersions.Add((model, version, "CatalogueModelCreated"));
                created++;
                continue;
            }

            if (!model.IsSystem)
            {
                unchanged++;
                continue;
            }

            bool metadataChanged = model.Name != cm.Name || model.Kind != cm.Kind || model.Description != cm.Description;
            model.Name = cm.Name;
            model.Kind = cm.Kind;
            model.Description = cm.Description;

            RiaModelVersion? current = model.Versions.FirstOrDefault(v => v.Id == model.CurrentVersionId);
            bool governedByCatalogue =
                (current is null || current.CreatedByUserId == CatalogueUserId)
                && !model.Versions.Any(v => v.Status is ModelVersionStatus.Draft or ModelVersionStatus.PendingApproval);
            if (current?.DefinitionHash != hash && governedByCatalogue)
            {
                foreach (RiaModelVersion previous in model.Versions.Where(v => v.Status == ModelVersionStatus.Approved))
                {
                    previous.Status = ModelVersionStatus.Retired;
                }

                RiaModelVersion version = ApprovedVersion(model.Versions.Max(v => v.Version) + 1, json, hash, now);
                model.Versions.Add(version);
                newVersions.Add((model, version, "CatalogueModelUpdated"));
                updated++;
            }
            else if (metadataChanged)
            {
                RiaAudit.Add(db, "CatalogueModelRenamed", AuditTypes.Model, model.Id, CatalogueUserId, new { cm.Code, triggeredByUserId });
                updated++;
            }
            else
            {
                unchanged++;
            }
        }

        await db.InTransactionAsync(
            async () =>
            {
                await db.SaveChangesAsync(ct);
                foreach ((RiaModel model, RiaModelVersion version, string audit) in newVersions)
                {
                    model.CurrentVersionId = version.Id;
                    RiaAudit.Add(
                        db,
                        audit,
                        AuditTypes.Model,
                        model.Id,
                        CatalogueUserId,
                        new { model.Code, versionId = version.Id, version.Version, version.DefinitionHash, changeNote = ChangeNote, triggeredByUserId }
                    );
                }

                if (newVersions.Count > 0 || created + updated > 0)
                {
                    RiaAudit.Add(db, "CatalogueSynced", AuditTypes.Catalogue, 0, triggeredByUserId, new { created, updated, unchanged });
                }

                await db.SaveChangesAsync(ct);
            },
            ct
        );

        int total = await db.Models.CountAsync(ct);
        return new CatalogueSyncResultDto(created, updated, unchanged, total);
    }

    private static RiaModelVersion ApprovedVersion(int number, string json, string hash, DateTime now) =>
        new()
        {
            Version = number,
            Status = ModelVersionStatus.Approved,
            DefinitionJson = json,
            DefinitionHash = hash,
            ChangeNote = ChangeNote,
            CreatedAt = now,
            CreatedByUserId = CatalogueUserId,
            ApprovedAt = now,
        };
}
