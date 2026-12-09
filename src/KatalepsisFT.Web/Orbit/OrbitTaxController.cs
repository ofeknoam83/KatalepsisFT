using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Orbit.Tax;
using KatalepsisFT.Web.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

public sealed record OrbitHarvestBody(List<string>? Assets);

/// <summary>Tax lots of client accounts, what could be harvested, and harvest proposals.</summary>
[Route("api/orbit")]
public class OrbitTaxController : RiaApiControllerBase
{
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("accounts/{id:int}/tax")]
    public Task<IActionResult> Get(int id, CancellationToken token) => SendAsync<TaxDto>(new GetAccountTaxQuery(id), token);

    /// <summary>What could be harvested across every account, or across one firm's.</summary>
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("tax/summary")]
    public Task<IActionResult> Summary([FromQuery] int? firmId, CancellationToken token) => SendAsync<TaxSummaryDto>(new GetTaxSummaryQuery(firmId), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: change a client's tax settings")]
    [HttpPut("accounts/{id:int}/tax/settings")]
    public Task<IActionResult> SaveSettings(int id, [FromBody] TaxSettingsInput body, CancellationToken token) => SendAsync<TaxDto>(new SaveTaxSettingsCommand(id, body), token);

    /// <summary>Builds a harvest proposal. It waits for approval like any other proposal.</summary>
    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: generate a tax-loss harvest proposal")]
    [HttpPost("accounts/{id:int}/tax/harvest")]
    public Task<IActionResult> Harvest(int id, [FromBody] OrbitHarvestBody? body, CancellationToken token) =>
        SendAsync<ProposalGenerationResult>(new GenerateHarvestCommand(id, body?.Assets), token);

    /// <summary>The lots a harvest proposal sells and what its sales have realised. 404 for any other kind of proposal.</summary>
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("proposals/{id:int}/harvest")]
    public Task<IActionResult> Outcome(int id, CancellationToken token) => SendAsync<HarvestOutcomeDto>(new GetHarvestOutcomeQuery(id), token);
}
