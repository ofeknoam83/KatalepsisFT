// Copied from Katalepsis Rest/Controllers/Ria/RiaAccountsController.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Execution;
using KatalepsisFT.Orbit.Features.Proposals;
using KatalepsisFT.Web.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

/// <summary>SMAs: CRUD, wallet links, model subscription, execution mode (Live needs an Admin approval), halts, proposals.</summary>
[Route("api/orbit/accounts")]
public class RiaAccountsController : RiaApiControllerBase
{
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet]
    public Task<IActionResult> GetAccounts([FromQuery] int? firmId, CancellationToken token) =>
        SendAsync<List<AccountSummary>>(new GetAccountsQuery(firmId), token);

    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("{id:int}")]
    public Task<IActionResult> GetAccount(int id, CancellationToken token) => SendAsync<AccountDetail>(new GetAccountQuery(id), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: create account")]
    [HttpPost]
    public Task<IActionResult> CreateAccount([FromBody] AccountInput body, CancellationToken token) =>
        SendAsync<AccountDetail>(new SaveAccountCommand(null, body), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: update account")]
    [HttpPut("{id:int}")]
    public Task<IActionResult> UpdateAccount(int id, [FromBody] AccountInput body, CancellationToken token) =>
        SendAsync<AccountDetail>(new SaveAccountCommand(id, body), token);

    /// <summary>Deletes the account with all its rows. 409 while it has an approved or executing proposal.</summary>
    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: delete account")]
    [HttpDelete("{id:int}")]
    public Task<IActionResult> DeleteAccount(int id, CancellationToken token) => SendAsync<object>(new DeleteAccountCommand(id), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: link wallet")]
    [HttpPost("{id:int}/wallets")]
    public Task<IActionResult> LinkWallet(int id, [FromBody] RiaLinkWalletBody body, CancellationToken token) =>
        SendAsync<AccountWalletDto>(new LinkWalletCommand(id, body.WalletId, body.Role), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: unlink wallet")]
    [HttpDelete("{id:int}/wallets/{linkId:int}")]
    public Task<IActionResult> UnlinkWallet(int id, int linkId, CancellationToken token) =>
        SendAsync<object>(new UnlinkWalletCommand(id, linkId), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: subscribe")]
    [HttpPost("{id:int}/subscription")]
    public Task<IActionResult> Subscribe(int id, [FromBody] RiaSubscriptionBody body, CancellationToken token) =>
        SendAsync<AccountDetail>(new SubscribeAccountCommand(id, body.ModelId), token);

    /// <summary>Paper and Testnet apply at once; Live opens a request for one Admin approval.</summary>
    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: set mode")]
    [HttpPost("{id:int}/mode")]
    public Task<IActionResult> SetMode(int id, [FromBody] RiaModeBody body, CancellationToken token) =>
        SendAsync<ModeDto>(new SetAccountModeCommand(id, body.Mode), token);

    [Authorize(Roles = AdminRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: approve live")]
    [HttpPost("{id:int}/mode/approve")]
    public Task<IActionResult> ApproveLive(int id, [FromBody] RiaCommentBody? body, CancellationToken token) =>
        SendAsync<ModeDto>(new ApproveLiveSwitchCommand(id, body?.Comment), token);

    /// <summary>Values the account now from its linked wallets (or the paper ledger) and returns it with the new snapshot.</summary>
    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: revalue")]
    [HttpPost("{id:int}/valuation")]
    public Task<IActionResult> Revalue(int id, CancellationToken token) => SendAsync<AccountDetail>(new RevalueAccountCommand(id), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: halt")]
    [HttpPost("{id:int}/halt")]
    public Task<IActionResult> Halt(int id, [FromBody] RiaReasonBody body, CancellationToken token) =>
        SendAsync<AccountDetail>(new HaltAccountCommand(id, body.Reason), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: resume")]
    [HttpPost("{id:int}/resume")]
    public Task<IActionResult> Resume(int id, [FromBody] RiaReasonBody? body, CancellationToken token) =>
        SendAsync<AccountDetail>(new ResumeAccountCommand(id, body?.Reason), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: generate proposal")]
    [HttpPost("{id:int}/proposals")]
    public Task<IActionResult> GenerateProposal(int id, [FromBody] RiaProposalKindBody body, CancellationToken token) =>
        SendAsync<ProposalGenerationResult>(new GenerateProposalCommand(id, body.Kind), token);
}
