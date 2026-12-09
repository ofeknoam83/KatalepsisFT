using KatalepsisFT.Orbit.DirectIndexing;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Web.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

/// <summary>Direct indexing: one client's own version of the index their account follows.</summary>
[Route("api/orbit/accounts/{id:int}/direct-index")]
public class OrbitDirectIndexController : RiaApiControllerBase
{
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet]
    public Task<IActionResult> Get(int id, CancellationToken token) => SendAsync<DirectIndexDto>(new GetDirectIndexQuery(id), token);

    /// <summary>What the client's index would be under the rules sent. Nothing is stored.</summary>
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpPost("preview")]
    public Task<IActionResult> Preview(int id, [FromBody] DirectIndexInput body, CancellationToken token) => SendAsync<DirectIndexDto>(new PreviewDirectIndexQuery(id, body), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: change a client's index rules")]
    [HttpPut]
    public Task<IActionResult> Save(int id, [FromBody] DirectIndexInput body, CancellationToken token) => SendAsync<DirectIndexDto>(new SaveDirectIndexCommand(id, body), token);
}
