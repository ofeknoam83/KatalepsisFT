using KatalepsisFT.Orbit.DirectIndexing;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Integration.MarketData;
using MediatR;

namespace KatalepsisFT.Orbit.Features.Accounts;

// Written here, not copied: Katalepsis has no direct indexing.

/// <summary>A client's index next to the index it comes from, for the rules stored on the account.</summary>
public sealed record GetDirectIndexQuery(int AccountId) : IRequest<IRequestEvent>;

/// <summary>The same comparison for rules that are being tried out. Nothing is stored.</summary>
public sealed record PreviewDirectIndexQuery(int AccountId, DirectIndexInput Input) : IRequest<IRequestEvent>;

/// <summary>Stores the rules and answers with the comparison they give.</summary>
public sealed record SaveDirectIndexCommand(int AccountId, DirectIndexInput Input) : IRequest<IRequestEvent>;

internal sealed class DirectIndexHandlers(DirectIndexService service, IUserAccessor user)
    : IRequestHandler<GetDirectIndexQuery, IRequestEvent>,
        IRequestHandler<PreviewDirectIndexQuery, IRequestEvent>,
        IRequestHandler<SaveDirectIndexCommand, IRequestEvent>
{
    public Task<IRequestEvent> Handle(GetDirectIndexQuery request, CancellationToken ct) => ReadAsync(request.AccountId, null, ct);

    public Task<IRequestEvent> Handle(PreviewDirectIndexQuery request, CancellationToken ct) =>
        DirectIndexService.Validate(request.Input) is { } problem ? Task.FromResult<IRequestEvent>(new InvalidEvent(problem)) : ReadAsync(request.AccountId, request.Input, ct);

    public async Task<IRequestEvent> Handle(SaveDirectIndexCommand request, CancellationToken ct)
    {
        DirectIndexSaveResult saved = await service.SaveAsync(request.AccountId, request.Input, user.UserId, ct);
        if (saved.NotFound)
        {
            return new NotFoundEvent();
        }

        if (!saved.Saved)
        {
            return saved.Conflict ? new ConflictEvent(saved.Problem!) : new InvalidEvent(saved.Problem);
        }

        return await ReadAsync(request.AccountId, null, ct);
    }

    private async Task<IRequestEvent> ReadAsync(int accountId, DirectIndexInput? whatIf, CancellationToken ct)
    {
        try
        {
            DirectIndexDto? found = await service.GetAsync(accountId, whatIf, ct);
            return found is null ? new NotFoundEvent() : new ContentEvent<DirectIndexDto>(found);
        }
        catch (MarketDataUnavailableException e)
        {
            return new ConflictEvent($"The index could not be worked out: {e.Message}");
        }
    }
}
