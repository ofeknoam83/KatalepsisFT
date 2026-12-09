using System.Security.Claims;
using KatalepsisFT.Orbit.Host;

namespace KatalepsisFT.Web.Orbit;

/// <summary>Tells Orbit who is signed in, from the session cookie of this system.</summary>
public sealed class OrbitUserAccessor(IHttpContextAccessor http) : IUserAccessor
{
    public ClaimsPrincipal User => http.HttpContext?.User ?? new ClaimsPrincipal(new ClaimsIdentity());

    public int UserId => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int id) ? id : 0;

    public string UserName => User.Identity?.Name ?? "Unknown";

    public string Email => User.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
}
