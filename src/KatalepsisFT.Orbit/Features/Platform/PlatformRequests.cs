// Copied from Katalepsis Horizen.Ria/Features/Platform/PlatformRequests.cs at commit 9847e4f.
using System.Text.Json;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Demo;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Hosting;
using KatalepsisFT.Orbit.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace KatalepsisFT.Orbit.Features.Platform;

public sealed record GetStatusQuery : IRequest<IRequestEvent>;

public sealed record GetAuditEventsQuery(string? SubjectType, int? SubjectId) : IRequest<IRequestEvent>;

public sealed record SeedDemoCommand : IRequest<IRequestEvent>;

public sealed record DeleteDemoCommand : IRequest<IRequestEvent>;

internal sealed class GetStatusQueryHandler(IOptions<RiaPlatformOptions> options, RiaRuntimeState state, IUserAccessor user)
    : IRequestHandler<GetStatusQuery, IRequestEvent>
{
    public Task<IRequestEvent> Handle(GetStatusQuery request, CancellationToken ct)
    {
        RiaPlatformOptions o = options.Value;
        bool ready = o.Enabled && (state.DatabaseReady || !o.ApplyMigrationsOnStartup);
        return Task.FromResult<IRequestEvent>(new ContentEvent<StatusDto>(new StatusDto(o.Enabled, ready, user.UserId)));
    }
}

internal sealed class GetAuditEventsQueryHandler(RiaDbContext db) : IRequestHandler<GetAuditEventsQuery, IRequestEvent>
{
    public const int MaxRows = 500;

    public async Task<IRequestEvent> Handle(GetAuditEventsQuery request, CancellationToken ct)
    {
        IQueryable<RiaAuditEvent> query = db.AuditEvents.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(request.SubjectType))
        {
            query = query.Where(e => e.SubjectType == request.SubjectType);
        }

        if (request.SubjectId is { } subjectId)
        {
            query = query.Where(e => e.SubjectId == subjectId);
        }

        List<RiaAuditEvent> rows = await query.OrderByDescending(e => e.Id).Take(MaxRows).ToListAsync(ct);
        return new ContentEvent<List<AuditEventDto>>(
            rows.Select(e => new AuditEventDto(e.Id, e.Type, e.SubjectType, e.SubjectId, e.UserId, Payload(e.PayloadJson), e.CreatedAt)).ToList()
        );
    }

    private static JsonElement Payload(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(new { raw = json });
        }
    }
}

internal sealed class SeedDemoCommandHandler(DemoSeeder seeder, IUserAccessor user) : IRequestHandler<SeedDemoCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(SeedDemoCommand request, CancellationToken ct)
    {
        try
        {
            return new ContentEvent<DemoResultDto>(await seeder.SeedAsync(DateTime.UtcNow.Date, user.UserId, ct));
        }
        catch (DemoDataUnavailableException e)
        {
            // Added here: the example data stands on real prices in this system.
            return new ConflictEvent(e.Message);
        }
    }
}

internal sealed class DeleteDemoCommandHandler(DemoSeeder seeder, IUserAccessor user) : IRequestHandler<DeleteDemoCommand, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(DeleteDemoCommand request, CancellationToken ct)
    {
        try
        {
            return new ContentEvent<DemoResultDto>(await seeder.DeleteAsync(user.UserId, ct));
        }
        catch (DemoDeletionBlockedException ex)
        {
            return new ConflictEvent(ex.Message);
        }
    }
}
