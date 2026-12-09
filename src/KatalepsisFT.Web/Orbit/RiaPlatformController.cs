// Copied from Katalepsis Rest/Controllers/Ria/RiaPlatformController.cs at commit 9847e4f.
using System.Text.Json;
using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Platform;
using KatalepsisFT.Web.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

/// <summary>Module status, audit trail and demo data.</summary>
[Route("api/orbit")]
public class RiaPlatformController : RiaApiControllerBase
{
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("status")]
    public Task<IActionResult> GetStatus(CancellationToken token) => SendAsync<StatusDto>(new GetStatusQuery(), token);

    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("audit")]
    public Task<IActionResult> GetAudit([FromQuery] string? subjectType, [FromQuery] int? subjectId, CancellationToken token) =>
        SendAsync<List<AuditEventDto>>(new GetAuditEventsQuery(subjectType, subjectId), token);

    /// <summary>Seeds the fictional demo RIAs (idempotent).</summary>
    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: seed demo")]
    [HttpPost("demo/seed")]
    public Task<IActionResult> SeedDemo(CancellationToken token) => SendAsync<DemoResultDto>(new SeedDemoCommand(), token);

    /// <summary>Removes demo firms and accounts with all their rows; nothing else.</summary>
    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: delete demo")]
    [HttpDelete("demo")]
    public Task<IActionResult> DeleteDemo(CancellationToken token) => SendAsync<DemoResultDto>(new DeleteDemoCommand(), token);
}
