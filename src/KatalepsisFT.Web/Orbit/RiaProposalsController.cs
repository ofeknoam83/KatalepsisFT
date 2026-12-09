// Copied from Katalepsis Rest/Controllers/Ria/RiaProposalsController.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Orbit.Features.Common;
using KatalepsisFT.Orbit.Features.Proposals;
using KatalepsisFT.Web.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KatalepsisFT.Web.Orbit;

/// <summary>Proposals: one approval by an Admin or Trader in every mode.</summary>
[Route("api/orbit/proposals")]
public class RiaProposalsController : RiaApiControllerBase
{
    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet]
    public Task<IActionResult> GetProposals([FromQuery] ProposalStatus? status, [FromQuery] int? accountId, CancellationToken token) =>
        SendAsync<List<ProposalSummary>>(new GetProposalsQuery(status, accountId), token);

    [Authorize(Roles = ReadRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [HttpGet("{id:int}")]
    public Task<IActionResult> GetProposal(int id, CancellationToken token) => SendAsync<ProposalDetail>(new GetProposalQuery(id), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: approve")]
    [HttpPost("{id:int}/approve")]
    public Task<IActionResult> Approve(int id, [FromBody] RiaCommentBody? body, CancellationToken token) =>
        SendAsync<ProposalDetail>(new ApproveProposalCommand(id, body?.Comment), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: reject")]
    [HttpPost("{id:int}/reject")]
    public Task<IActionResult> Reject(int id, [FromBody] RiaCommentBody? body, CancellationToken token) =>
        SendAsync<ProposalDetail>(new RejectProposalCommand(id, body?.Comment), token);

    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: cancel")]
    [HttpPost("{id:int}/cancel")]
    public Task<IActionResult> Cancel(int id, [FromBody] RiaCommentBody? body, CancellationToken token) =>
        SendAsync<ProposalDetail>(new CancelProposalCommand(id, body?.Comment), token);

    /// <summary>Execution parameters of one order (the body replaces the order's set); only while the proposal waits for approval. Withdraws given approvals.</summary>
    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: set order execution")]
    [HttpPut("{id:int}/orders/{orderId:int}/execution")]
    public Task<IActionResult> SetOrderExecution(int id, int orderId, [FromBody] ExecutionParametersInput? body, CancellationToken token) =>
        SendAsync<ProposalDetail>(new SetProposalExecutionCommand(id, orderId, body), token);

    /// <summary>Applies the members given to every order of the proposal (e.g. wait and keep-alive for the batch). Withdraws given approvals.</summary>
    [Authorize(Roles = WriteRoles, AuthenticationSchemes = RiaAuth.Scheme)]
    [Audit("Orbit: set proposal execution")]
    [HttpPut("{id:int}/execution")]
    public Task<IActionResult> SetProposalExecution(int id, [FromBody] ExecutionParametersInput? body, CancellationToken token) =>
        SendAsync<ProposalDetail>(new SetProposalExecutionCommand(id, null, body), token);
}
