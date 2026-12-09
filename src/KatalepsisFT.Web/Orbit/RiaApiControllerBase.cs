// Copied from Katalepsis Rest/Controllers/Ria/RiaApiControllerBase.cs at commit 9847e4f.
using System.Text.Json;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit;
using KatalepsisFT.Orbit.Features.Api;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

/// <summary>
/// Shared base of the RIA controllers. Successful payloads are written with the module's own JSON convention
/// (<see cref="RiaJson.ApiOptions"/>: camelCase, enums as strings, dictionary keys such as "BTC" kept as they are, nulls written), because the
/// host's Newtonsoft settings would lowercase dictionary keys and write enums as numbers. Errors map as in
/// <see cref="RiaControllerBase"/>.
/// </summary>
public abstract class RiaApiControllerBase : RiaControllerBase
{
    protected const string ReadRoles = $"{Roles.Admin}, {Roles.Trader}, {Roles.Analyst}";
    protected const string WriteRoles = $"{Roles.Admin}, {Roles.Trader}";
    protected const string AdminRoles = Roles.Admin;

    protected async Task<IActionResult> SendAsync<T>(IRequest<IRequestEvent> request, CancellationToken token)
    {
        // What an audited call was about, for this system's audit trail: the part of the address after api/orbit/.
        HttpContext.Items[KatalepsisFT.Web.Audit.AuditFilter.SubjectItem] ??= "Orbit " + (Request.Path.Value ?? string.Empty).Replace("/api/orbit/", string.Empty, StringComparison.OrdinalIgnoreCase);
        IRequestEvent result = await Sender.Send(request, token);
        if (result is ContentEvent<T> content)
        {
            T data = content.GetData();
            string json = JsonSerializer.Serialize(data, data?.GetType() ?? typeof(T), RiaJson.ApiOptions);
            return Content(json, "application/json; charset=utf-8");
        }

        return GetActionResult<T>(result);
    }
}
