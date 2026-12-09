// Copied from Katalepsis Rest/Controllers/Ria/RiaWalletsController.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Orbit.Features.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

/// <summary>Existing exchange wallets an SMA could link to (read-only view of the Wallets page data, no credentials).</summary>
[Route("api/orbit/wallets")]
public class RiaWalletsController : RiaApiControllerBase
{
    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("available")]
    public Task<IActionResult> GetAvailable([FromQuery] WalletRole? role, CancellationToken token) =>
        SendAsync<List<AvailableWalletDto>>(new GetAvailableWalletsQuery(role), token);
}
