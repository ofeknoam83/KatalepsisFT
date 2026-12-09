using System.Globalization;
using System.Security.Claims;
using FluentValidation;
using FluentValidation.Results;
using KatalepsisFT.Application.Alerts;
using KatalepsisFT.Application.Auth;
using KatalepsisFT.Application.Screening;
using KatalepsisFT.Domain.Access;
using KatalepsisFT.Persistence.Identity;
using KatalepsisFT.Web.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Screening;

/// <summary>
/// Checks of addresses and transfers against the screening provider, and the review of what was flagged. Everyone
/// signed in can read; only an Admin can run a check or decide a review.
/// </summary>
[ApiController]
[Route("api")]
public sealed class ScreeningController(ScreeningService screening, UserManager<AppUser> users, IValidator<ScreeningRequest> requestValidator, IValidator<NoteRequest> noteValidator) : ControllerBase
{
    [HttpGet("funds/{fundId:int}/screenings")]
    public async Task<ActionResult<ScreeningPageDto>> ListAsync(int fundId, CancellationToken cancellationToken)
    {
        ScreeningPageDto? page = await screening.ListAsync(fundId, cancellationToken);
        return page is null ? NotFound() : page;
    }

    /// <summary>Checks an address or a transfer now. The result is kept whatever it is, including "could not screen".</summary>
    [Authorize(Roles = Roles.Admin)]
    [Audit("Screening check run", Fund = "fundId")]
    [HttpPost("funds/{fundId:int}/screenings")]
    public async Task<IActionResult> CheckAsync(int fundId, ScreeningRequest request, CancellationToken cancellationToken) =>
        await InvalidAsync(requestValidator, request, cancellationToken) ?? Result(await screening.CheckAsync(fundId, request.Input, await ActorAsync(), cancellationToken));

    [Authorize(Roles = Roles.Admin)]
    [Audit("Screening check run again", Screening = "id")]
    [HttpPost("screenings/{id:long}/again")]
    public async Task<IActionResult> AgainAsync(long id, CancellationToken cancellationToken) => Result(await screening.CheckAgainAsync(id, await ActorAsync(), cancellationToken));

    [Authorize(Roles = Roles.Admin)]
    [Audit("Screening review assigned", Screening = "id")]
    [HttpPost("screenings/{id:long}/assign")]
    public async Task<IActionResult> AssignAsync(long id, AssignRequest request, CancellationToken cancellationToken)
    {
        Actor? assignee = null;
        if (request.UserId is int userId)
        {
            AppUser? user = await users.FindByIdAsync(userId.ToString(CultureInfo.InvariantCulture));
            if (user is null)
            {
                return BadRequest(new ErrorResponse("That person does not exist."));
            }

            assignee = Describe(user);
        }

        return Result(await screening.AssignAsync(id, await ActorAsync(), assignee, cancellationToken));
    }

    [Authorize(Roles = Roles.Admin)]
    [Audit("Screening check commented on", Screening = "id")]
    [HttpPost("screenings/{id:long}/comment")]
    public async Task<IActionResult> CommentAsync(long id, NoteRequest request, CancellationToken cancellationToken)
    {
        if (await InvalidAsync(noteValidator, request, cancellationToken) is { } invalid)
        {
            return invalid;
        }

        return string.IsNullOrWhiteSpace(request.Note) ? BadRequest(new ErrorResponse("Write a comment first.")) : Result(await screening.CommentAsync(id, await ActorAsync(), request.Note, cancellationToken));
    }

    /// <summary>Clears a flag. The reason is what an auditor reads later, so there is no clearing without one.</summary>
    [Authorize(Roles = Roles.Admin)]
    [Audit("Screening flag cleared", Screening = "id")]
    [HttpPost("screenings/{id:long}/clear")]
    public async Task<IActionResult> ClearAsync(long id, NoteRequest request, CancellationToken cancellationToken)
    {
        if (await InvalidAsync(noteValidator, request, cancellationToken) is { } invalid)
        {
            return invalid;
        }

        return string.IsNullOrWhiteSpace(request.Note)
            ? BadRequest(new ErrorResponse("Write why this flag is acceptable before clearing it."))
            : Result(await screening.ClearAsync(id, await ActorAsync(), request.Note, cancellationToken));
    }

    [Authorize(Roles = Roles.Admin)]
    [Audit("Screening flag escalated", Screening = "id")]
    [HttpPost("screenings/{id:long}/escalate")]
    public async Task<IActionResult> EscalateAsync(long id, NoteRequest request, CancellationToken cancellationToken) =>
        await InvalidAsync(noteValidator, request, cancellationToken) ?? Result(await screening.EscalateAsync(id, await ActorAsync(), request.Note, cancellationToken));

    /// <summary>Removes the checks people asked for on this fund and the alerts they raised. The checks of connected wallets stay.</summary>
    [Authorize(Roles = Roles.Admin)]
    [Audit("Screening checks removed", Fund = "fundId")]
    [HttpDelete("funds/{fundId:int}/screenings")]
    public async Task<IActionResult> RemoveAsync(int fundId, CancellationToken cancellationToken)
    {
        AlertChange<ScreeningRemovedDto> change = await screening.RemoveAskedForAsync(fundId, cancellationToken);
        if (change.Value is { } removed)
        {
            HttpContext.Items[AuditFilter.DetailItem] = $"{removed.Checks} {(removed.Checks == 1 ? "check" : "checks")} asked for by people, and the alerts they raised";
            return Ok(removed);
        }

        return change.Error is null ? NotFound() : Conflict(new ErrorResponse(change.Error));
    }

    private IActionResult Result(AlertChange<ScreeningCheckDto> change)
    {
        if (change.Value is not null)
        {
            return Ok(change.Value);
        }

        return change.Error is null ? NotFound() : Conflict(new ErrorResponse(change.Error));
    }

    private async Task<IActionResult?> InvalidAsync<T>(IValidator<T> validator, T request, CancellationToken cancellationToken)
    {
        ValidationResult validation = await validator.ValidateAsync(request, cancellationToken);
        return validation.IsValid ? null : BadRequest(new ErrorResponse(validation.Errors[0].ErrorMessage));
    }

    private async Task<Actor> ActorAsync()
    {
        AppUser? user = await users.GetUserAsync(User);
        return user is null ? new Actor(int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture), User.Identity?.Name ?? "Unknown") : Describe(user);
    }

    private static Actor Describe(AppUser user) => new(user.Id, string.IsNullOrWhiteSpace(user.DisplayName) ? user.Email ?? $"User {user.Id}" : user.DisplayName);
}
