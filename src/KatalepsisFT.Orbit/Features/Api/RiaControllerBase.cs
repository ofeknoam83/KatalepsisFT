// Copied from Katalepsis Horizen.Ria/Features/Api/RiaControllerBase.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Hosting;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace KatalepsisFT.Orbit.Features.Api;

/// <summary>Authentication scheme of this system's API: the sign-in cookie (value of IdentityConstants.ApplicationScheme).</summary>
public static class RiaAuth
{
    public const string Scheme = "Identity.Application";
}

/// <summary>
/// Base for every RIA controller (the controllers themselves live in Rest/Controllers/Ria).
/// Authenticated, gated by <see cref="RiaEnabledAttribute"/>, and mapping request events like the existing MyControllerBase.
/// </summary>
[RiaEnabled]
[ApiController]
[Authorize(AuthenticationSchemes = RiaAuth.Scheme)]
public abstract class RiaControllerBase : ControllerBase
{
    private ISender? _sender;

    protected ISender Sender => _sender ??= HttpContext.RequestServices.GetRequiredService<ISender>();

    protected IActionResult GetActionResult<T>(IRequestEvent result)
    {
        return result switch
        {
            NotFoundEvent => NotFound(),
            NoContentEvent => NoContent(),
            ContentEvent<T> contentEvent => Ok(contentEvent.GetData()),
            InvalidEvent invalidEvent => BadRequest(invalidEvent.GetReason()),
            ConflictEvent conflictEvent => Conflict(conflictEvent.GetReason()),
            ForbidEvent forbidEvent => StatusCode(StatusCodes.Status403Forbidden, forbidEvent.GetReason()),
            _ => StatusCode(StatusCodes.Status500InternalServerError),
        };
    }
}
