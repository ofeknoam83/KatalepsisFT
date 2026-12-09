using KatalepsisFT.Application.Performance;
using KatalepsisFT.Application.Risk;
using KatalepsisFT.Domain.Alerts;
using KatalepsisFT.Domain.Funds;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Application.Alerts;

/// <summary>
/// Compares every rule of a fund with the latest figures. A condition that starts to hold raises one alert; while it
/// keeps holding that alert is only refreshed; when it stops the alert is closed as recovered.
/// </summary>
public sealed class AlertEvaluator(IFtDbContext database, RiskService risk, VenueExposureService venues, TimeProvider clock)
{
    public const string RuleSwitchedOff = "The rule was switched off.";

    private const decimal MaxStoredValue = 9_999_999_999m;

    public async Task<EvaluationResultDto> EvaluateAsync(int fundId, CancellationToken cancellationToken)
    {
        await SyncMandateRulesAsync(fundId, cancellationToken);
        List<AlertRule> rules = await database.AlertRules.Include(r => r.Alerts).Where(r => r.FundId == fundId).ToListAsync(cancellationToken);
        FundMetrics? metrics = await risk.GetFundMetricsAsync(fundId, cancellationToken);
        // Where the money sits is read only when a rule asks about it.
        VenueBook? venueBook = rules.Any(r => r.IsEnabled && r.Metric == AlertMetric.LargestVenueOverNav) ? await venues.LoadAsync(fundId, cancellationToken) : null;
        // Flagged screening checks are counted from the checks themselves, so a fund with nothing valued yet is still covered.
        int? waitingChecks = rules.Any(r => r.IsEnabled && r.Metric == AlertMetric.FlaggedChecksWaitingForReview)
            ? await database.ScreeningChecks.CountAsync(c => c.FundId == fundId && c.State == Domain.Screening.ScreeningState.Flagged && c.Review == Domain.Screening.ReviewState.Open, cancellationToken)
            : null;
        DateTimeOffset now = clock.GetUtcNow();
        DateOnly dataDate = metrics?.AsOf ?? DateOnly.FromDateTime(now.UtcDateTime);
        int raised = 0,
            recovered = 0;

        foreach (AlertRule rule in rules)
        {
            Alert? latest = rule.Alerts.OrderByDescending(a => a.RaisedAt).ThenByDescending(a => a.Id).FirstOrDefault();
            // Two checks running at once can each raise the same alert. Only the newest is followed from here on, so
            // any older one still open is closed now rather than left open for good.
            foreach (Alert twin in rule.Alerts.Where(a => a.IsActive && a != latest).ToList())
            {
                Close(twin, now, "Raised twice; the newer alert carries on.");
            }

            if (!rule.IsEnabled)
            {
                if (latest is { IsActive: true })
                {
                    Close(latest, now, RuleSwitchedOff);
                    recovered++;
                }

                continue;
            }

            ScopeMetrics? scope = metrics?.Scopes.FirstOrDefault(s => s.Kind.ToString() == rule.ScopeKind.ToString() && s.Id == rule.ScopeId);
            (decimal Value, string? Subject)? figure = scope is null ? null : Figure(rule.Metric, scope);
            if (rule.Metric == AlertMetric.LargestVenueOverNav && scope is not null)
            {
                figure = venueBook?.Largest(h => rule.ScopeKind switch
                {
                    AlertScopeKind.Sleeve => h.SleeveId == rule.ScopeId,
                    AlertScopeKind.Manager => h.ManagerId == rule.ScopeId,
                    _ => true,
                }) is { } largest
                    ? (largest.Share, largest.Venue)
                    : null;
            }

            if (rule.Metric == AlertMetric.FlaggedChecksWaitingForReview)
            {
                figure = rule.ScopeKind == AlertScopeKind.Fund && waitingChecks is int waiting ? (waiting, null) : null;
            }

            if (figure is { } read)
            {
                // The column holds ten digits before the point; a figure beyond that (days to sell with next to no volume) is capped, not allowed to stop every alert from saving.
                figure = (Math.Clamp(read.Value, -MaxStoredValue, MaxStoredValue), read.Subject);
            }

            if (figure is null)
            {
                // No figure, no verdict: an alert is neither raised nor closed on missing data. The exception is a
                // sleeve or manager that the figures were worked out without, because it holds nothing any more (a
                // retired manager, an emptied sleeve): its alert would otherwise stay open for ever.
                if (metrics is not null && scope is null && latest is { IsActive: true } && rule.Metric != AlertMetric.FlaggedChecksWaitingForReview)
                {
                    Close(latest, now, "Nothing is held there any more.");
                    recovered++;
                }

                continue;
            }

            if (rule.IsBreachedBy(figure.Value.Value))
            {
                if (latest is { IsActive: true })
                {
                    latest.Value = figure.Value.Value;
                    latest.PeakValue = rule.Operator == AlertOperator.Above ? Math.Max(latest.PeakValue, figure.Value.Value) : Math.Min(latest.PeakValue, figure.Value.Value);
                    latest.Subject = figure.Value.Subject;
                    latest.Threshold = rule.Threshold;
                    latest.LastSeenAt = now;
                    latest.DataDate = dataDate;
                }
                else if (latest is not { ResolvedWhileBreaching: true })
                {
                    Alert alert = new()
                    {
                        Status = AlertStatus.Open,
                        Subject = figure.Value.Subject,
                        Value = figure.Value.Value,
                        PeakValue = figure.Value.Value,
                        Threshold = rule.Threshold,
                        DataDate = dataDate,
                        RaisedAt = now,
                        LastSeenAt = now,
                    };
                    alert.Record(AlertActionKind.Raised, now, null, null);
                    rule.Alerts.Add(alert);
                    raised++;
                }
            }
            else if (latest is { IsActive: true })
            {
                Close(latest, now, null);
                recovered++;
            }
            else if (latest is { ResolvedWhileBreaching: true })
            {
                latest.ResolvedWhileBreaching = false;
            }
        }

        await database.SaveChangesAsync(cancellationToken);
        return new EvaluationResultDto(raised, recovered, rules.Count(r => r.Alerts.Any(a => a.IsActive)));
    }

    /// <summary>The figure a metric reads for a scope, and the asset or manager it is about; null when there is none.</summary>
    public static (decimal Value, string? Subject)? Figure(AlertMetric metric, ScopeMetrics scope) =>
        metric switch
        {
            AlertMetric.GrossExposureOverNav => (scope.GrossOverNav, null),
            AlertMetric.NetExposureOverNav => (scope.NetOverNav, null),
            AlertMetric.LargestAssetOverNav => scope.LargestAsset is null ? null : (scope.LargestAssetOverNav, scope.LargestAsset),
            AlertMetric.DeepestManagerDrawdown => scope.WorstDrawdown is double drawdown ? (Math.Round((decimal)drawdown, 6), scope.Kind == PerformanceScope.Manager ? null : scope.WorstManager) : null,
            AlertMetric.SlowestDaysToLiquidate => scope.SlowestDays is double days ? (Math.Round((decimal)days, 2), scope.SlowestAsset) : null,
            AlertMetric.ValueAtRiskOverNav => scope.VarOverNav is decimal var ? (var, null) : null,
            AlertMetric.DayReturn => scope.DayReturn is double day ? (Math.Round((decimal)day, 6), null) : null,
            _ => null,
        };

    public static (AlertMetric Metric, AlertOperator Operator) ForMandate(MandateLimitKind kind) =>
        kind switch
        {
            MandateLimitKind.GrossExposureMax => (AlertMetric.GrossExposureOverNav, AlertOperator.Above),
            MandateLimitKind.NetExposureMin => (AlertMetric.NetExposureOverNav, AlertOperator.Below),
            MandateLimitKind.NetExposureMax => (AlertMetric.NetExposureOverNav, AlertOperator.Above),
            MandateLimitKind.SingleAssetMax => (AlertMetric.LargestAssetOverNav, AlertOperator.Above),
            MandateLimitKind.ManagerDrawdownMin => (AlertMetric.DeepestManagerDrawdown, AlertOperator.Below),
            MandateLimitKind.DaysToLiquidateMax => (AlertMetric.SlowestDaysToLiquidate, AlertOperator.Above),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown mandate limit."),
        };

    private static void Close(Alert alert, DateTimeOffset now, string? note)
    {
        alert.Status = AlertStatus.Resolved;
        alert.ResolvedAt = now;
        alert.SnoozedUntil = null;
        alert.Record(AlertActionKind.Recovered, now, null, null, note);
    }

    /// <summary>Every mandate limit has exactly one rule, critical by default, whose threshold follows the limit.</summary>
    private async Task SyncMandateRulesAsync(int fundId, CancellationToken cancellationToken)
    {
        List<MandateLimit> limits = await database.MandateLimits.Where(l => l.Sleeve.FundId == fundId).ToListAsync(cancellationToken);
        List<AlertRule> existing = await database.AlertRules.Where(r => r.FundId == fundId && r.MandateLimitId != null).ToListAsync(cancellationToken);
        foreach (MandateLimit limit in limits)
        {
            (AlertMetric metric, AlertOperator op) = ForMandate(limit.Kind);
            AlertRule? rule = existing.FirstOrDefault(r => r.MandateLimitId == limit.Id);
            if (rule is null)
            {
                database.AlertRules.Add(
                    new AlertRule
                    {
                        FundId = fundId,
                        ScopeKind = AlertScopeKind.Sleeve,
                        ScopeId = limit.SleeveId,
                        Metric = metric,
                        Operator = op,
                        Threshold = limit.Value,
                        Severity = AlertSeverity.Critical,
                        MandateLimitId = limit.Id,
                        CreatedAt = clock.GetUtcNow(),
                    }
                );
            }
            else
            {
                rule.Threshold = limit.Value;
            }
        }

        await database.SaveChangesAsync(cancellationToken);
    }
}
