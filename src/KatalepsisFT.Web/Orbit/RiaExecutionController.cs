// Copied from Katalepsis Rest/Controllers/Ria/RiaExecutionController.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Execution;
using KatalepsisFT.Web.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

/// <summary>Module-wide execution status and halt. A module halt is released by an Admin other than the one who halted.</summary>
[Route("api/orbit/execution")]
public class RiaExecutionController : RiaApiControllerBase
{
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("status")]
    public Task<IActionResult> GetStatus(CancellationToken token) => SendAsync<ExecutionStatusDto>(new GetExecutionStatusQuery(), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: halt")]
    [HttpPost("halt")]
    public Task<IActionResult> Halt([FromBody] RiaReasonBody body, CancellationToken token) =>
        SendAsync<ExecutionStatusDto>(new HaltModuleCommand(body.Reason), token);

    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: release")]
    [HttpPost("halts/{haltId:int}/release")]
    public Task<IActionResult> Release(int haltId, CancellationToken token) =>
        SendAsync<ExecutionStatusDto>(new ReleaseHaltCommand(haltId), token);
}
