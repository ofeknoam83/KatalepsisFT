using System.Security.Claims;

namespace KatalepsisFT.Orbit.Host;

/// <summary>Who is making the request. Implemented by the web service from the signed-in session.</summary>
public interface IUserAccessor
{
    ClaimsPrincipal User { get; }

    int UserId { get; }

    string UserName { get; }

    string Email { get; }
}

/// <summary>
/// The role names Orbit checks. They are this system's roles: Admin changes firms, models and approvals; Trader
/// also writes accounts and proposals; Viewer reads. Katalepsis' read-only "Analyst" is the Viewer here.
/// </summary>
public static class Roles
{
    public const string Admin = "Admin";
    public const string Trader = "Trader";
    public const string Analyst = "Viewer";
}

/// <summary>The caller in a host where nobody is signed in: the worker and the jobs. Their entries carry user 0.</summary>
public sealed class SystemUserAccessor : IUserAccessor
{
    public ClaimsPrincipal User { get; } = new(new ClaimsIdentity());

    public int UserId => 0;

    public string UserName => "System";

    public string Email => string.Empty;
}
