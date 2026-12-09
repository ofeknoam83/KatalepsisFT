// Copied from Katalepsis Horizen.Ria.Tests/Features/CatalogueSyncTests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Demo;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

public class CatalogueSyncTests : IDisposable
{
    private const int Trigger = 42;

    private readonly RiaTestDb _t = new();
    private readonly IReadOnlyList<CatalogueModel> _models = TestCatalogue.Models();

    public void Dispose() => _t.Dispose();

    private Task<CatalogueSyncResultDto> Sync(IReadOnlyList<CatalogueModel>? models = null, int user = Trigger)
    {
        using RiaDbContext db = _t.NewContext();
        return new CatalogueSync(db, TestCatalogue.Stub(models ?? _models)).SyncAsync(user, default);
    }

    private async Task<List<RiaModel>> LoadAsync()
    {
        await using RiaDbContext db = _t.NewContext();
        return await db.Models.AsNoTracking().Include(m => m.Versions).OrderBy(m => m.Code).ToListAsync();
    }

    [Fact]
    public async Task Sync_inserts_every_catalogue_model_as_version_one_approved_by_user_zero()
    {
        CatalogueSyncResultDto result = await Sync();

        result.ShouldBe(new CatalogueSyncResultDto(_models.Count, 0, 0, _models.Count));
        List<RiaModel> stored = await LoadAsync();
        stored.Select(m => m.Code).ShouldBe(_models.Select(m => m.Code).OrderBy(c => c, StringComparer.Ordinal));
        foreach (RiaModel model in stored)
        {
            CatalogueModel source = _models.Single(m => m.Code == model.Code);
            model.Name.ShouldBe(source.Name);
            model.Kind.ShouldBe(source.Kind);
            model.Description.ShouldBe(source.Description);
            model.IsSystem.ShouldBeTrue();
            model.CreatedByUserId.ShouldBe(CatalogueSync.CatalogueUserId);

            RiaModelVersion version = model.Versions.ShouldHaveSingleItem();
            version.Version.ShouldBe(1);
            version.Status.ShouldBe(ModelVersionStatus.Approved);
            version.CreatedByUserId.ShouldBe(0);
            version.ChangeNote.ShouldBe("Platform catalogue");
            version.ApprovedAt.ShouldNotBeNull();
            version.DefinitionJson.ShouldBe(RiaJson.Serialize(source.Definition));
            version.DefinitionHash.ShouldBe(DefinitionHash.Compute(version.DefinitionJson));
            model.CurrentVersionId.ShouldBe(version.Id);
        }
    }

    [Fact]
    public async Task Sync_twice_does_not_duplicate_models_versions_or_audit_rows()
    {
        await Sync();
        int audit = await _t.NewContext().AuditEvents.CountAsync();

        CatalogueSyncResultDto second = await Sync();

        second.ShouldBe(new CatalogueSyncResultDto(0, 0, _models.Count, _models.Count));
        await using RiaDbContext db = _t.NewContext();
        (await db.Models.CountAsync()).ShouldBe(_models.Count);
        (await db.ModelVersions.CountAsync()).ShouldBe(_models.Count);
        (await db.AuditEvents.CountAsync()).ShouldBe(audit, "a sync that changes nothing writes nothing");
        (await LoadAsync()).ShouldAllBe(m => m.Versions.Single().Version == 1 && m.CurrentVersionId == m.Versions.Single().Id);
    }

    [Fact]
    public async Task Sync_keeps_a_single_model_when_the_catalogue_lists_a_code_twice()
    {
        List<CatalogueModel> doubled = [.. _models, _models[0] with { Name = "Duplicate name" }];

        CatalogueSyncResultDto result = await Sync(doubled);

        result.Created.ShouldBe(_models.Count);
        (await LoadAsync()).Single(m => m.Code == _models[0].Code).Name.ShouldBe(_models[0].Name);
    }

    [Fact]
    public async Task Sync_writes_one_audit_event_per_created_model_and_a_summary_event()
    {
        await Sync();

        await using RiaDbContext db = _t.NewContext();
        List<RiaAuditEvent> created = await db.AuditEvents.Where(e => e.Type == "CatalogueModelCreated").ToListAsync();
        created.Count.ShouldBe(_models.Count);
        created.ShouldAllBe(e => e.SubjectType == AuditTypes.Model && e.UserId == CatalogueSync.CatalogueUserId);
        created.Select(e => e.SubjectId).OrderBy(i => i).ToList().ShouldBe(await db.Models.Select(m => m.Id).OrderBy(i => i).ToListAsync());
        created.ShouldAllBe(e => e.PayloadJson.Contains("Platform catalogue") && e.PayloadJson.Contains($"\"triggeredByUserId\":{Trigger}"));

        RiaAuditEvent summary = await db.AuditEvents.SingleAsync(e => e.Type == "CatalogueSynced");
        summary.SubjectType.ShouldBe(AuditTypes.Catalogue);
        summary.UserId.ShouldBe(Trigger);
        summary.PayloadJson.ShouldContain($"\"created\":{_models.Count}");
    }

    [Fact]
    public async Task Sync_does_not_overwrite_a_newer_user_approved_version()
    {
        await Sync();
        const string code = "core-balanced";
        int userVersionId;
        string userJson = RiaJson.Serialize(TestCatalogue.Static(("BTC", 0.9m), ("USDC", 0.1m)));
        await using (RiaDbContext db = _t.NewContext())
        {
            RiaModel model = await db.Models.Include(m => m.Versions).SingleAsync(m => m.Code == code);
            model.Versions.Single().Status = ModelVersionStatus.Retired;
            var v2 = new RiaModelVersion
            {
                Version = 2,
                Status = ModelVersionStatus.Approved,
                DefinitionJson = userJson,
                DefinitionHash = DefinitionHash.Compute(userJson),
                ChangeNote = "Admin tweak",
                CreatedAt = DateTime.UtcNow,
                CreatedByUserId = 5,
                ApprovedAt = DateTime.UtcNow,
            };
            model.Versions.Add(v2);
            await db.SaveChangesAsync();
            model.CurrentVersionId = v2.Id;
            await db.SaveChangesAsync();
            userVersionId = v2.Id;
        }

        // The catalogue definition is the shipped one (differs from the user's) and, in a second run, even changes again.
        CatalogueModel changed = _models.Single(m => m.Code == code) with { Definition = TestCatalogue.Static(("BTC", 0.40m), ("ETH", 0.60m)) };
        CatalogueSyncResultDto unchanged = await Sync();
        CatalogueSyncResultDto afterChange = await Sync([changed, .. _models.Where(m => m.Code != code)]);

        unchanged.Updated.ShouldBe(0);
        afterChange.Updated.ShouldBe(0);
        RiaModel stored = (await LoadAsync()).Single(m => m.Code == code);
        stored.Versions.Count.ShouldBe(2);
        stored.CurrentVersionId.ShouldBe(userVersionId);
        RiaModelVersion current = stored.Versions.Single(v => v.Id == userVersionId);
        current.Status.ShouldBe(ModelVersionStatus.Approved);
        current.DefinitionJson.ShouldBe(userJson);
        current.CreatedByUserId.ShouldBe(5);
        stored.Versions.Single(v => v.Version == 1).Status.ShouldBe(ModelVersionStatus.Retired);
    }

    [Theory]
    [InlineData(ModelVersionStatus.Draft)]
    [InlineData(ModelVersionStatus.PendingApproval)]
    public async Task Sync_leaves_the_definition_alone_while_an_admin_version_is_in_progress(ModelVersionStatus inProgress)
    {
        await Sync();
        await using (RiaDbContext db = _t.NewContext())
        {
            RiaModel model = await db.Models.SingleAsync(m => m.Code == "core-balanced");
            db.ModelVersions.Add(
                new RiaModelVersion
                {
                    ModelId = model.Id,
                    Version = 2,
                    Status = inProgress,
                    DefinitionJson = "{}",
                    DefinitionHash = DefinitionHash.Compute("{}"),
                    CreatedAt = DateTime.UtcNow,
                    CreatedByUserId = 5,
                }
            );
            await db.SaveChangesAsync();
        }

        CatalogueModel changed = _models.Single(m => m.Code == "core-balanced") with { Definition = TestCatalogue.Static(("BTC", 1m)) };
        CatalogueSyncResultDto result = await Sync([changed, .. _models.Where(m => m.Code != "core-balanced")]);

        result.Updated.ShouldBe(0);
        RiaModel stored = (await LoadAsync()).Single(m => m.Code == "core-balanced");
        stored.Versions.Count.ShouldBe(2);
        stored.Versions.Single(v => v.Version == 1).Status.ShouldBe(ModelVersionStatus.Approved);
    }

    [Fact]
    public async Task A_changed_catalogue_definition_becomes_a_new_approved_catalogue_version_and_retires_the_old_one()
    {
        await Sync();
        string oldJson = RiaJson.Serialize(_models.Single(m => m.Code == "core-balanced").Definition);
        ModelDefinition next = TestCatalogue.Static(("BTC", 0.55m), ("ETH", 0.25m), ("SOL", 0.05m), ("USDC", 0.15m));
        CatalogueModel changed = _models.Single(m => m.Code == "core-balanced") with { Definition = next };

        CatalogueSyncResultDto result = await Sync([changed, .. _models.Where(m => m.Code != "core-balanced")], user: 77);

        result.ShouldBe(new CatalogueSyncResultDto(0, 1, _models.Count - 1, _models.Count));
        RiaModel stored = (await LoadAsync()).Single(m => m.Code == "core-balanced");
        stored.Versions.Count.ShouldBe(2);
        RiaModelVersion v1 = stored.Versions.Single(v => v.Version == 1);
        RiaModelVersion v2 = stored.Versions.Single(v => v.Version == 2);
        v1.Status.ShouldBe(ModelVersionStatus.Retired);
        v1.DefinitionJson.ShouldBe(oldJson);
        v2.Status.ShouldBe(ModelVersionStatus.Approved);
        v2.CreatedByUserId.ShouldBe(0);
        v2.ChangeNote.ShouldBe("Platform catalogue");
        v2.DefinitionJson.ShouldBe(RiaJson.Serialize(next));
        stored.CurrentVersionId.ShouldBe(v2.Id);
        (await _t.NewContext().AuditEvents.CountAsync(e => e.Type == "CatalogueModelUpdated" && e.SubjectId == stored.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task A_metadata_only_change_updates_the_model_without_a_new_version_and_is_audited()
    {
        await Sync();
        CatalogueModel renamed = _models.Single(m => m.Code == "bitcoin-first") with { Name = "Bitcoin First v2", Description = "New text" };

        CatalogueSyncResultDto result = await Sync([renamed, .. _models.Where(m => m.Code != "bitcoin-first")]);

        result.Updated.ShouldBe(1);
        RiaModel stored = (await LoadAsync()).Single(m => m.Code == "bitcoin-first");
        stored.Name.ShouldBe("Bitcoin First v2");
        stored.Description.ShouldBe("New text");
        stored.Versions.ShouldHaveSingleItem();
        (await _t.NewContext().AuditEvents.CountAsync(e => e.Type == "CatalogueModelRenamed" && e.SubjectId == stored.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task A_user_created_model_with_a_catalogue_code_is_never_touched()
    {
        RiaModelVersion own = Seed.Model(_t.Db, "core-balanced", TestCatalogue.Static(("ETH", 1m)));
        string ownJson = own.DefinitionJson;

        CatalogueSyncResultDto result = await Sync();

        result.Created.ShouldBe(_models.Count - 1);
        result.Unchanged.ShouldBe(1);
        RiaModel stored = (await LoadAsync()).Single(m => m.Code == "core-balanced");
        stored.IsSystem.ShouldBeFalse();
        stored.Name.ShouldBe("core-balanced");
        stored.Versions.ShouldHaveSingleItem().DefinitionJson.ShouldBe(ownJson);
        stored.CurrentVersionId.ShouldBe(own.Id);
    }

    [Fact]
    public async Task Models_whose_code_is_not_in_the_catalogue_are_left_alone()
    {
        Seed.Model(_t.Db, "custom-only");

        await Sync();

        (await LoadAsync()).Select(m => m.Code).ShouldContain("custom-only");
        (await _t.NewContext().Models.CountAsync()).ShouldBe(_models.Count + 1);
    }

    [Fact]
    public async Task Sync_over_the_real_catalogue_inserts_all_models_once()
    {
        await using RiaDbContext db = _t.NewContext();
        var sync = new CatalogueSync(db, new ModelCatalogue());
        int expected = new ModelCatalogue().GetModels().Count;

        (await sync.SyncAsync(1, default)).Created.ShouldBe(expected);
        (await sync.SyncAsync(1, default)).Created.ShouldBe(0);

        (await _t.NewContext().ModelVersions.CountAsync(v => v.Version == 1 && v.Status == ModelVersionStatus.Approved && v.CreatedByUserId == 0)).ShouldBe(expected);
        expected.ShouldBe(26, "design §4 ships 26 models");
    }
}
