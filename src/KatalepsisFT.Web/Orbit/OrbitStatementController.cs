using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Orbit.Statements;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

/// <summary>The client statement and the fee the firms' assets earn.</summary>
[Route("api/orbit")]
public class OrbitStatementController(StatementService statements) : RiaApiControllerBase
{
    /// <summary>The statement as a page of its own: it opens in a browser tab and prints to a PDF from there.</summary>
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("accounts/{id:int}/statement")]
    public async Task<IActionResult> Statement(int id, CancellationToken token)
    {
        string? page = await statements.ClientStatementAsync(id, token);
        if (page is null)
        {
            return NotFound();
        }

        // The page carries its own styles and one line of script for its print button, and loads nothing from anywhere.
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; frame-ancestors 'none'";
        return Content(page, "text/html; charset=utf-8");
    }

    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("fees/summary")]
    public async Task<IActionResult> Fees([FromQuery] int? firmId, CancellationToken token) => Ok(await statements.FeesAsync(firmId, token));
}
