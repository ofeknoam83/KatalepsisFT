// Copied from Katalepsis Horizen.Ria/Execution/ProposalService.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Integration;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>
/// Builds a proposal for one account: holdings → engine target → firm policy and account restrictions → parent orders
/// → pre-trade checks. Proposals with a blocking failure are still saved (Rejected, with the reason) so the UI can show why.
/// </summary>
public sealed class ProposalService(
    RiaDbContext db,
    AccountData data,
    AccountEvaluator evaluator,
    IExistingWalletReader walletReader,
    IOptions<RiaPlatformOptions> options,
    TimeProvider time,
    ILogger<ProposalService> logger
) : IProposalService
{
    public async Task<ProposalGenerationResult> GenerateAsync(int accountId, ProposalKind kind, int userId, CancellationToken cancellationToken)
    {
        try
        {
            return await GenerateCoreAsync(accountId, kind, userId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RIA: proposal generation failed for account {AccountId}.", accountId);
            // Details stay in the logs: exception text from venue clients or the database is not shown to users.
            return Fail("Proposal generation failed unexpectedly; the details are in the server logs.");
        }
    }

    private async Task<ProposalGenerationResult> GenerateCoreAsync(int accountId, ProposalKind kind, int userId, CancellationToken cancellationToken)
    {
        RiaAccount? account = await db
            .Accounts.AsNoTracking()
            .Include(a => a.Wallets)
            .Include(a => a.Firm)
            .FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return Fail($"Account {accountId} not found.");
        }

        if (account.Stage == RiaAccountStage.Closed)
        {
            return Fail("The account is closed.");
        }

        AccountModelContext? model = await data.LoadModelAsync(account, cancellationToken);
        if (model is null)
        {
            return Fail("The account does not follow a model.");
        }

        if (HoldingsSource.PaperTradingBlocker(account, account.Wallets) is { } paperBlocker)
        {
            return Fail(paperBlocker);
        }

        // One open proposal per account: two approved proposals built from the same holdings would trade twice.
        int? openProposalId = await db
            .Proposals.AsNoTracking()
            .Where(p =>
                p.AccountId == account.Id
                && (p.Status == ProposalStatus.PendingApproval || p.Status == ProposalStatus.Approved || p.Status == ProposalStatus.Executing)
            )
            .Select(p => (int?)p.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (openProposalId is int openId)
        {
            return Fail($"Proposal {openId} for this account is still open; approve, reject or cancel it first.");
        }

        bool moduleHalted = await data.IsModuleHaltedAsync(cancellationToken);
        PreTradeCheckResult halt = PreTradeChecks.Halt(account, moduleHalted);
        if (!halt.Passed)
        {
            return new ProposalGenerationResult(false, null, halt.Detail, [halt]);
        }

        AccountEvaluation evaluation = await evaluator.EvaluateAsync(account, model, kind, cancellationToken);
        if (evaluation.Valuation.NavUsd <= 0)
        {
            return Fail("The account has no value to invest (NAV is zero). Fund the account or check the venue balances.");
        }

        RiaPlatformOptions settings = options.Value;
        OrderBuildResult build = OrderBuilder.Build(
            new OrderBuildInput
            {
                Valuation = evaluation.Valuation,
                Target = evaluation.Policy.Target,
                Market = evaluation.Market,
                MinTradeUsd = model.Definition.Rebalance.MinTradeUsd,
                Band = model.Definition.Rebalance.Band,
                TwapMinutes = Math.Max(1, model.Definition.Rebalance.TwapMinutes),
                CostBps = settings.PaperCostBps,
                Wallets = evaluation.WalletsByRole,
            }
        );
        if (build.Orders.Count == 0)
        {
            return Fail("No orders are needed: the account is at its target within the minimum trade size.");
        }

        var walletInfo = new Dictionary<int, ExistingWalletInfo?>();
        var walletUsage = new Dictionary<int, string?>();
        if (account.Mode != ExecutionMode.Paper)
        {
            foreach (int walletId in build.Orders.Where(o => o.WalletId is not null).Select(o => o.WalletId!.Value).Distinct())
            {
                walletInfo[walletId] = await walletReader.GetAsync(walletId, cancellationToken);
                walletUsage[walletId] = await walletReader.GetActiveUsageAsync(walletId, cancellationToken);
            }
        }

        DateTime now = time.GetUtcNow().UtcDateTime;
        List<PreTradeCheckResult> checks = PreTradeChecks.Run(
            new PreTradeCheckInput
            {
                Account = account,
                Firm = account.Firm,
                Mode = account.Mode,
                ModuleHalted = moduleHalted,
                Definition = model.Definition,
                Policy = evaluation.Policy,
                Build = build,
                Valuation = evaluation.Valuation,
                Market = evaluation.Market,
                Holdings = evaluation.Holdings,
                Wallets = evaluation.WalletsByRole,
                WalletInfo = walletInfo,
                WalletUsage = walletUsage,
                ExecutedTodayUsd = await data.GetExecutedTodayUsdAsync(account.Id, now, cancellationToken),
                Options = settings,
            }
        );
        if (kind == ProposalKind.Rebalance && !evaluation.RawTarget.RebalanceDue)
        {
            checks.Add(
                new PreTradeCheckResult(
                    CheckCodes.RebalanceDue,
                    "Rebalance due",
                    false,
                    false,
                    "The model's calendar and band say no rebalance is due yet; this proposal was requested manually."
                )
            );
        }

        bool approvable = PreTradeChecks.IsApprovable(checks);
        string? error = approvable
            ? null
            : Truncate(
                "Blocked by pre-trade checks: " + string.Join(" ", checks.Where(c => c.Blocking && !c.Passed).Select(c => $"[{c.Code}] {c.Detail}")),
                2000
            );

        var proposal = new RiaProposal
        {
            AccountId = account.Id,
            ModelVersionId = model.Version.Id,
            Kind = kind,
            Status = approvable ? ProposalStatus.PendingApproval : ProposalStatus.Rejected,
            Mode = account.Mode,
            NavUsd = Math.Round(evaluation.Valuation.NavUsd, 2),
            TargetsJson = RiaJson.Serialize(
                new ProposalTargets
                {
                    NavUsd = evaluation.Valuation.NavUsd,
                    AsOf = evaluation.Market.AsOf == default ? now : evaluation.Market.AsOf,
                    Target = evaluation.Policy.Target,
                    HoldingsBefore = evaluation.Valuation.Lines,
                    WeightsAfter = build.WeightsAfter,
                    EstimatedCostBps = build.EstimatedCostBps,
                    RulesChangedAt = model.Restrictions.ChangedAt,
                }
            ),
            ChecksJson = RiaJson.Serialize(checks),
            RequiredApprovals = 1,
            Error = error,
            CreatedAt = now,
            CreatedByUserId = userId,
        };
        foreach (RiaProposalOrder order in build.Orders)
        {
            proposal.Orders.Add(order);
        }

        db.Proposals.Add(proposal);
        await db.SaveChangesAsync(cancellationToken);

        db.AuditEvents.Add(
            new RiaAuditEvent
            {
                Type = "ProposalGenerated",
                SubjectType = "Proposal",
                SubjectId = proposal.Id,
                UserId = userId,
                PayloadJson = RiaJson.Serialize(
                    new
                    {
                        accountId = account.Id,
                        kind,
                        mode = account.Mode,
                        status = proposal.Status,
                        navUsd = proposal.NavUsd,
                        orderCount = build.Orders.Count,
                        notionalUsd = build.Orders.Sum(o => o.NotionalUsd),
                        failedChecks = checks.Where(c => !c.Passed).Select(c => c.Code).ToList(),
                    }
                ),
                CreatedAt = now,
            }
        );
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "RIA: proposal {ProposalId} for account {AccountId}: {Status}, {Orders} orders.",
            proposal.Id,
            account.Id,
            proposal.Status,
            build.Orders.Count
        );
        return new ProposalGenerationResult(approvable, proposal.Id, error, checks);
    }

    private static ProposalGenerationResult Fail(string error) => new(false, null, error, []);

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
