// Copied from Katalepsis Rest/Controllers/Ria/RiaBacktestsController.cs at commit 9847e4f.
using System.Text.Json.Nodes;
using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Orbit.Features.Backtesting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

/// <summary>One backtest run with its stored result (written by the backtest worker).</summary>
[Route("api/orbit/backtests")]
public class RiaBacktestsController : RiaApiControllerBase
{
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("{id:int}")]
    public Task<IActionResult> GetBacktest(int id, CancellationToken token) => SendAsync<JsonObject>(new GetBacktestQuery(id), token);
}
