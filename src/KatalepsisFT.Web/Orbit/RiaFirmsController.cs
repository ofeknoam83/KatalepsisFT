// Copied from Katalepsis Rest/Controllers/Ria/RiaFirmsController.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Firms;
using KatalepsisFT.Web.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

/// <summary>RIA firms. Everyone with a role reads; only Admins create, edit or delete.</summary>
[Route("api/orbit/firms")]
public class RiaFirmsController : RiaApiControllerBase
{
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet]
    public Task<IActionResult> GetFirms(CancellationToken token) => SendAsync<List<FirmSummary>>(new GetFirmsQuery(), token);

    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("{id:int}")]
    public Task<IActionResult> GetFirm(int id, CancellationToken token) => SendAsync<FirmDetail>(new GetFirmQuery(id), token);

    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: create firm")]
    [HttpPost]
    public Task<IActionResult> CreateFirm([FromBody] FirmInput body, CancellationToken token) =>
        SendAsync<FirmDetail>(new SaveFirmCommand(null, body), token);

    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: update firm")]
    [HttpPut("{id:int}")]
    public Task<IActionResult> UpdateFirm(int id, [FromBody] FirmInput body, CancellationToken token) =>
        SendAsync<FirmDetail>(new SaveFirmCommand(id, body), token);

    /// <summary>Deletes the firm and all its accounts. 409 while an account has an approved or executing proposal.</summary>
    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: delete firm")]
    [HttpDelete("{id:int}")]
    public Task<IActionResult> DeleteFirm(int id, CancellationToken token) => SendAsync<object>(new DeleteFirmCommand(id), token);
}
