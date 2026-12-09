// Copied from Katalepsis Rest/Controllers/Ria/RiaModelsController.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Orbit.Features.Backtesting;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Models;
using KatalepsisFT.Web.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

/// <summary>Model library: versions with Admin approval, target preview, backtests, catalogue sync.</summary>
[Route("api/orbit/models")]
public class RiaModelsController : RiaApiControllerBase
{
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet]
    public Task<IActionResult> GetModels([FromQuery] ModelKind? kind, CancellationToken token) =>
        SendAsync<List<ModelSummary>>(new GetModelsQuery(kind), token);

    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("{id:int}")]
    public Task<IActionResult> GetModel(int id, CancellationToken token) => SendAsync<ModelDetail>(new GetModelQuery(id), token);

    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: create model")]
    [HttpPost]
    public Task<IActionResult> CreateModel([FromBody] CreateModelInput body, CancellationToken token) =>
        SendAsync<ModelDetail>(new CreateModelCommand(body), token);

    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: create version")]
    [HttpPost("{id:int}/versions")]
    public Task<IActionResult> CreateVersion(int id, [FromBody] RiaModelVersionBody body, CancellationToken token) =>
        SendAsync<ModelDetail>(new CreateModelVersionCommand(id, body.Definition, body.ChangeNote), token);

    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: submit")]
    [HttpPost("{id:int}/versions/{versionId:int}/submit")]
    public Task<IActionResult> Submit(int id, int versionId, [FromBody] RiaCommentBody? body, CancellationToken token) =>
        SendAsync<ModelDetail>(new DecideModelVersionCommand(id, versionId, VersionAction.Submit, body?.Comment), token);

    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: approve")]
    [HttpPost("{id:int}/versions/{versionId:int}/approve")]
    public Task<IActionResult> Approve(int id, int versionId, [FromBody] RiaCommentBody? body, CancellationToken token) =>
        SendAsync<ModelDetail>(new DecideModelVersionCommand(id, versionId, VersionAction.Approve, body?.Comment), token);

    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: reject")]
    [HttpPost("{id:int}/versions/{versionId:int}/reject")]
    public Task<IActionResult> Reject(int id, int versionId, [FromBody] RiaCommentBody? body, CancellationToken token) =>
        SendAsync<ModelDetail>(new DecideModelVersionCommand(id, versionId, VersionAction.Reject, body?.Comment), token);

    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("{id:int}/preview")]
    public Task<IActionResult> Preview(int id, CancellationToken token) => SendAsync<ModelPreviewDto>(new GetModelPreviewQuery(id), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: queue backtest")]
    [HttpPost("{id:int}/backtests")]
    public Task<IActionResult> QueueBacktest(int id, [FromBody] BacktestInput body, CancellationToken token) =>
        SendAsync<CreatedIdDto>(new QueueBacktestCommand(id, body), token);

    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("{id:int}/backtests")]
    public Task<IActionResult> GetBacktests(int id, CancellationToken token) =>
        SendAsync<List<BacktestListItem>>(new GetModelBacktestsQuery(id), token);

    /// <summary>Upserts the platform catalogue models (version 1, Approved, user 0).</summary>
    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: sync catalogue")]
    [HttpPost("catalogue/sync")]
    public Task<IActionResult> SyncCatalogue(CancellationToken token) =>
        SendAsync<CatalogueSyncResultDto>(new SyncCatalogueCommand(), token);
}
