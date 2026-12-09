using System.Security.Claims;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Persistence;

namespace KatalepsisFT.Web.Orbit;

/// <summary>Tells Orbit who is signed in, from the session cookie of this system.</summary>
public sealed class OrbitUserAccessor(IHttpContextAccessor http, FtDbContext users) : IUserAccessor
{
    private string? _name;

    public ClaimsPrincipal User => http.HttpContext?.User ?? new ClaimsPrincipal(new ClaimsIdentity());

    public int UserId => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int id) ? id : 0;

    /// <summary>The name the person goes by here (the session itself carries the sign-in email), read once per request.</summary>
    public string UserName
    {
        get
        {
            if (_name is not null)
            {
                return _name;
            }

            int id = UserId;
            string? display = id == 0 ? null : users.Users.Where(u => u.Id == id).Select(u => u.DisplayName).FirstOrDefault();
            return _name = string.IsNullOrWhiteSpace(display) ? User.Identity?.Name ?? "Unknown" : display;
        }
    }

    public string Email => User.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
}
