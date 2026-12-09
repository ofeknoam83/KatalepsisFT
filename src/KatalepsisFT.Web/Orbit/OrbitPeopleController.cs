using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Web.Orbit;

public sealed record OrbitPerson(int Id, string Name);

/// <summary>
/// Orbit records who did something by their user id. This gives the screens the names that go with the ids, and
/// nothing else about anybody.
/// </summary>
[Route("api/orbit/people")]
public class OrbitPeopleController(FtDbContext users) : RiaApiControllerBase
{
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken token) =>
        Ok(await users.Users.AsNoTracking().OrderBy(u => u.Id).Select(u => new OrbitPerson(u.Id, u.DisplayName != "" ? u.DisplayName : "User " + u.Id)).ToListAsync(token));
}
