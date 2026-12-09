using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Integration.MarketData;
using KatalepsisFT.Orbit.Tax;
using MediatR;

namespace KatalepsisFT.Orbit.Features.Accounts;

// Written here, not copied: Katalepsis has no tax lots.

public sealed record GetAccountTaxQuery(int AccountId) : IRequest<IRequestEvent>;

public sealed record GetTaxSummaryQuery(int? FirmId) : IRequest<IRequestEvent>;

public sealed record SaveTaxSettingsCommand(int AccountId, TaxSettingsInput Input) : IRequest<IRequestEvent>;

/// <summary>Builds a tax-loss harvest proposal for the account; with assets given, only those are harvested.</summary>
public sealed record GenerateHarvestCommand(int AccountId, IReadOnlyCollection<string>? Assets) : IRequest<IRequestEvent>;

public sealed record GetHarvestOutcomeQuery(int ProposalId) : IRequest<IRequestEvent>;

internal sealed class TaxHandlers(TaxService tax, HarvestService harvest, IUserAccessor user)
    : IRequestHandler<GetAccountTaxQuery, IRequestEvent>,
        IRequestHandler<GetTaxSummaryQuery, IRequestEvent>,
        IRequestHandler<SaveTaxSettingsCommand, IRequestEvent>,
        IRequestHandler<GenerateHarvestCommand, IRequestEvent>,
        IRequestHandler<GetHarvestOutcomeQuery, IRequestEvent>
{
    public async Task<IRequestEvent> Handle(GetAccountTaxQuery request, CancellationToken ct) =>
        await tax.GetAsync(request.AccountId, ct) is { } found ? new ContentEvent<TaxDto>(found) : new NotFoundEvent();

    public async Task<IRequestEvent> Handle(GetTaxSummaryQuery request, CancellationToken ct) => new ContentEvent<TaxSummaryDto>(await tax.SummaryAsync(request.FirmId, ct));

    public async Task<IRequestEvent> Handle(SaveTaxSettingsCommand request, CancellationToken ct)
    {
        if (await tax.SaveSettingsAsync(request.AccountId, request.Input, user.UserId, ct) is { } problem)
        {
            return problem.StartsWith("The account does not exist", StringComparison.Ordinal) ? new NotFoundEvent() : new InvalidEvent(problem);
        }

        return await tax.GetAsync(request.AccountId, ct) is { } found ? new ContentEvent<TaxDto>(found) : new NotFoundEvent();
    }

    public async Task<IRequestEvent> Handle(GenerateHarvestCommand request, CancellationToken ct)
    {
        try
        {
            return new ContentEvent<ProposalGenerationResult>(await harvest.GenerateAsync(request.AccountId, request.Assets, user.UserId, ct));
        }
        catch (MarketDataUnavailableException e)
        {
            return new ConflictEvent($"The account could not be valued: {e.Message}");
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            // Two requests for the same account at the same moment: the other one won.
            return new ConflictEvent("This account was being changed at the same moment. Try again.");
        }
    }

    public async Task<IRequestEvent> Handle(GetHarvestOutcomeQuery request, CancellationToken ct) =>
        await harvest.OutcomeAsync(request.ProposalId, ct) is { } found ? new ContentEvent<HarvestOutcomeDto>(found) : new NotFoundEvent();
}
