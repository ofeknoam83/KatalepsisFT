using System.Globalization;
using System.Net;
using System.Text;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Execution;
using KatalepsisFT.Orbit.Integration.MarketData;
using KatalepsisFT.Orbit.Persistence;
using KatalepsisFT.Orbit.Tax;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Statements;

public sealed record FirmFeeRow(int FirmId, string FirmName, decimal FeeBps, decimal AumUsd, decimal YearlyUsd, decimal AccruedThisQuarterUsd);

public sealed record FeeSummaryDto(IReadOnlyList<FirmFeeRow> Firms, decimal YearlyUsd, decimal AccruedThisQuarterUsd);

/// <summary>
/// Written here, not copied. What the client is sent: one page with what the account is worth, how it has done
/// against bitcoin, what it holds against its target, what was traded, and its tax position. It is a page of its
/// own that opens in a browser tab and prints to a PDF, built the same way as this system's fund factsheet.
/// Also the platform fee each firm's assets earn, as a figure; nothing is billed.
/// </summary>
public sealed class StatementService(RiaDbContext db, TaxService tax, BinancePublicClient binance, TimeProvider time)
{
    private static readonly CultureInfo Plain = CultureInfo.InvariantCulture;

    /// <summary>The fee on each firm's assets: what it comes to in a year at today's assets, and what has built up since the quarter began.</summary>
    public async Task<FeeSummaryDto> FeesAsync(int? firmId, CancellationToken cancellationToken)
    {
        DateTime now = time.GetUtcNow().UtcDateTime;
        DateTime quarterStart = new(now.Year, (now.Month - 1) / 3 * 3 + 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var firms = await db.Firms.AsNoTracking().Where(f => firmId == null || f.Id == firmId).Select(f => new { f.Id, f.Name, f.PlatformFeeBps }).ToListAsync(cancellationToken);
        var rows = new List<FirmFeeRow>();
        foreach (var firm in firms)
        {
            List<int> accountIds = await db.Accounts.AsNoTracking().Where(a => a.FirmId == firm.Id && a.Stage != RiaAccountStage.Closed).Select(a => a.Id).ToListAsync(cancellationToken);
            decimal aum = 0m,
                accrued = 0m;
            foreach (int accountId in accountIds)
            {
                List<(DateTime AsOf, decimal Nav)> history = (await db.PositionSnapshots.AsNoTracking().Where(s => s.AccountId == accountId && s.AsOf >= quarterStart.AddDays(-14)).OrderBy(s => s.AsOf).Select(s => new { s.AsOf, s.NavUsd }).ToListAsync(cancellationToken))
                    .Select(s => (s.AsOf, s.NavUsd))
                    .ToList();
                if (history.Count == 0)
                {
                    continue;
                }

                aum += history[^1].Nav;
                // Each valuation's worth earns the fee until the next one.
                for (int i = 0; i < history.Count; i++)
                {
                    DateTime from = history[i].AsOf < quarterStart ? quarterStart : history[i].AsOf;
                    DateTime to = i + 1 < history.Count ? history[i + 1].AsOf : now;
                    if (to > from)
                    {
                        accrued += history[i].Nav * firm.PlatformFeeBps / 10_000m * (decimal)(to - from).TotalDays / 365m;
                    }
                }
            }

            rows.Add(new FirmFeeRow(firm.Id, firm.Name, firm.PlatformFeeBps, Math.Round(aum, 2), Math.Round(aum * firm.PlatformFeeBps / 10_000m, 2), Math.Round(accrued, 2)));
        }

        return new FeeSummaryDto(rows.OrderByDescending(r => r.AumUsd).ToList(), rows.Sum(r => r.YearlyUsd), rows.Sum(r => r.AccruedThisQuarterUsd));
    }

    /// <summary>The statement as a page of HTML; null when the account does not exist or has never been valued.</summary>
    public async Task<string?> ClientStatementAsync(int accountId, CancellationToken cancellationToken)
    {
        RiaAccount? account = await db.Accounts.AsNoTracking().Include(a => a.Firm).FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return null;
        }

        // Values only, and one a day (the last): an account valued every hour for a year would otherwise be thousands of points.
        List<Point> history = (await db.PositionSnapshots.AsNoTracking().Where(s => s.AccountId == accountId).OrderBy(s => s.AsOf).Select(s => new { s.AsOf, s.NavUsd }).ToListAsync(cancellationToken))
            .GroupBy(s => s.AsOf.Date)
            .Select(g => new Point(g.Last().AsOf, g.Last().NavUsd))
            .ToList();
        if (history.Count == 0)
        {
            return null;
        }

        DateTime now = time.GetUtcNow().UtcDateTime;
        Point latest = history[^1];
        string holdingsJson = await db.PositionSnapshots.AsNoTracking().Where(s => s.AccountId == accountId).OrderByDescending(s => s.AsOf).Select(s => s.HoldingsJson).FirstAsync(cancellationToken);
        List<HoldingLine> lines = RiaJson.Deserialize<List<HoldingLine>>(holdingsJson);
        string? modelName = await db
            .Subscriptions.AsNoTracking()
            .Where(s => s.AccountId == accountId && s.EndedAt == null)
            .Join(db.Models.AsNoTracking(), s => s.ModelId, m => m.Id, (s, m) => m.Name)
            .FirstOrDefaultAsync(cancellationToken);
        RiaAccountRestrictions rules = RiaJson.Deserialize<RiaAccountRestrictions>(account.RestrictionsJson);
        TaxDto? taxes = await tax.GetAsync(accountId, cancellationToken);
        var trades = await db
            .Proposals.AsNoTracking()
            .Where(p => p.AccountId == accountId && p.CompletedAt != null && p.CompletedAt >= now.AddYears(-1) && (p.Status == ProposalStatus.Completed || p.Status == ProposalStatus.PartiallyCompleted))
            .OrderByDescending(p => p.CompletedAt)
            .Select(p => new { p.Id, p.Kind, p.CompletedAt, Orders = p.Orders.Count, Notional = p.Orders.Sum(o => o.FilledQuantity * o.AveragePrice) })
            .Take(12)
            .ToListAsync(cancellationToken);
        decimal feeBps = account.Firm?.PlatformFeeBps ?? 0m;

        // Bitcoin over the same dates, for the comparison. Without it the statement still stands, with no benchmark.
        List<decimal?> bitcoin = history.Select(_ => (decimal?)null).ToList();
        try
        {
            DailySeries? series = await binance.GetRecentDailyAsync("BTC", (int)(now - history[0].AsOf).TotalDays + 10, cancellationToken);
            if (series is not null && series.Closes.Count > 0)
            {
                int cursor = 0;
                decimal last = series.Closes[0];
                for (int i = 0; i < history.Count; i++)
                {
                    while (cursor < series.Days.Count && series.Days[cursor].Date <= history[i].AsOf.Date)
                    {
                        last = series.Closes[cursor];
                        cursor++;
                    }

                    bitcoin[i] = history[i].AsOf.Date >= now.Date ? series.LatestPrice : last;
                }
            }
        }
        catch (MarketDataUnavailableException)
        {
            // No benchmark this time.
        }

        StringBuilder h = new();
        h.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        h.Append("<title>").Append(E(account.Name)).Append(" statement</title><style>");
        // The same sheet as the fund factsheet (KatalepsisFT.Application/Reports/ReportService.cs), so the two read as one family.
        h.Append(
            "body{font:13px/1.45 -apple-system,'Segoe UI',Inter,Arial,sans-serif;color:#1f1f1f;margin:0;background:#f5f6f8}"
                + ".sheet{max-width:920px;margin:0 auto;background:#fff;padding:28px 32px}"
                + "h1{font-size:22px;margin:0}h2{font-size:14px;margin:22px 0 8px;border-bottom:1px solid #e5e5e5;padding-bottom:4px}"
                + ".sub{color:#8c8c8c;margin:2px 0 16px}.tiles{display:flex;gap:10px;flex-wrap:wrap}"
                + ".tile{flex:1 1 150px;border:1px solid #ececec;border-radius:6px;padding:8px 12px}.tile .k{color:#8c8c8c;font-size:11px}.tile .v{font-size:18px;font-weight:600}.tile .d{color:#595959;font-size:11px}"
                + "table{border-collapse:collapse;width:100%}th,td{padding:5px 8px;border-bottom:1px solid #f0f0f0;text-align:left}th{font-size:11px;color:#595959;font-weight:600;background:#fafafa}"
                + ".n{text-align:right;font-variant-numeric:tabular-nums;white-space:nowrap}.up{color:#006300}.down{color:#cf1322}.total td{font-weight:600;background:#fafafa}"
                + ".foot{color:#8c8c8c;font-size:11px;margin-top:22px}.tag{display:inline-block;border:1px solid #ffe58f;background:#fffbe6;color:#ad6800;border-radius:4px;padding:0 6px;font-size:11px;margin-left:8px;vertical-align:middle;font-weight:400}"
                + ".print{float:right;font:inherit;padding:4px 12px;border:1px solid #d9d9d9;border-radius:4px;background:#fff;cursor:pointer}.two{display:flex;gap:24px;flex-wrap:wrap}.two>div{flex:1 1 320px}"
                + "@media print{body{background:#fff}.sheet{padding:0;max-width:none}.print{display:none}h2{break-after:avoid}table{break-inside:auto}tr{break-inside:avoid}}@page{size:A4;margin:14mm}"
        );
        h.Append("</style></head><body><div class=\"sheet\">");
        h.Append("<button class=\"print\" onclick=\"window.print()\">Print or save as PDF</button>");
        h.Append("<h1>").Append(E(account.Name));
        if (account.IsDemo)
        {
            h.Append("<span class=\"tag\">Example account</span>");
        }

        h.Append("</h1><div class=\"sub\">Statement as of ").Append(latest.AsOf.ToString("d MMMM yyyy", Plain)).Append(" (UTC) · ").Append(E(account.Firm?.Name ?? string.Empty));
        h.Append(" · ").Append(E(TypeName(account.AccountType)));
        if (!string.IsNullOrWhiteSpace(account.Custodian))
        {
            h.Append(" · held at ").Append(E(account.Custodian));
        }

        h.Append("</div>");

        decimal start = history[0].NavUsd;
        decimal? sinceStart = Change(start, latest.NavUsd);
        decimal? bitcoinSinceStart = bitcoin[0] is decimal b0 && bitcoin[^1] is decimal b1 ? Change(b0, b1) : null;
        h.Append("<div class=\"tiles\">");
        Tile(h, "Account value", Usd(latest.NavUsd), $"Started at {Usd(start)} on {history[0].AsOf.ToString("d MMM yyyy", Plain)}");
        Tile(h, "Change since the start", Pct(sinceStart), bitcoinSinceStart is null ? "Bitcoin –" : $"Bitcoin {Pct(bitcoinSinceStart)}", sinceStart);
        Tile(h, "Against bitcoin", Pct(sinceStart - bitcoinSinceStart), "difference over the same period", sinceStart - bitcoinSinceStart);
        Tile(h, "Portfolio", E(modelName ?? "No model yet"), Rules(rules) is { Length: > 0 } ownRules ? ownRules : "followed as published");
        if (taxes is { Taxable: true })
        {
            Tile(h, $"Realised in {taxes.RealisedThisYear.Year}", SignedUsd(taxes.RealisedThisYear.TotalUsd), $"Short term {SignedUsd(taxes.RealisedThisYear.ShortTermUsd)} · long term {SignedUsd(taxes.RealisedThisYear.LongTermUsd)}", taxes.RealisedThisYear.TotalUsd);
        }

        h.Append("</div>");

        h.Append("<h2>Account value against bitcoin, since the start</h2>").Append(Chart(history, bitcoin, account.Name));

        h.Append("<h2>Change by period</h2><table><tr><th>Period</th><th class=\"n\">This account</th><th class=\"n\">Bitcoin</th><th class=\"n\">Difference</th></tr>");
        foreach ((string label, DateTime from) in new[] { ("1 month", now.AddMonths(-1)), ("3 months", now.AddMonths(-3)), ("Year to date", new DateTime(now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc)), ("1 year", now.AddYears(-1)), ("Since the start", history[0].AsOf) })
        {
            int at = history.FindLastIndex(s => s.AsOf <= from);
            if (at < 0)
            {
                at = 0;
            }

            decimal? own = Change(history[at].NavUsd, latest.NavUsd);
            decimal? btc = bitcoin[at] is decimal f && bitcoin[^1] is decimal t ? Change(f, t) : null;
            h.Append("<tr><td>").Append(label).Append("</td>").Append(Cell(own)).Append(Cell(btc)).Append(Cell(own - btc)).Append("</tr>");
        }

        h.Append("</table>");

        h.Append("<h2>Holdings against target</h2><table><tr><th>Asset</th><th>Held as</th><th class=\"n\">Quantity</th><th class=\"n\">Price</th><th class=\"n\">Value</th><th class=\"n\">Share</th><th class=\"n\">Target</th><th class=\"n\">Difference</th></tr>");
        foreach (HoldingLine line in lines.OrderByDescending(l => Math.Abs(l.ValueUsd)))
        {
            decimal? difference = line.TargetWeight is decimal target ? line.Weight - target : null;
            h.Append("<tr><td>").Append(E(line.Asset)).Append("</td><td>").Append(E(line.Instrument)).Append("</td>");
            h.Append("<td class=\"n\">").Append(line.Quantity.ToString("#,##0.########", Plain)).Append("</td>");
            h.Append("<td class=\"n\">").Append(Price(line.PriceUsd)).Append("</td><td class=\"n\">").Append(Usd(line.ValueUsd)).Append("</td>");
            h.Append("<td class=\"n\">").Append(Share(line.Weight)).Append("</td><td class=\"n\">").Append(line.TargetWeight is decimal tw ? Share(tw) : "–").Append("</td>");
            h.Append("<td class=\"n\">").Append(difference is decimal d ? Points(d) : "–").Append("</td></tr>");
        }

        h.Append("<tr class=\"total\"><td colspan=\"4\">Account value</td><td class=\"n\">").Append(Usd(latest.NavUsd)).Append("</td><td colspan=\"3\"></td></tr></table>");

        h.Append("<div class=\"two\"><div><h2>Trading in the last twelve months</h2>");
        if (trades.Count == 0)
        {
            h.Append("<p>Nothing was traded.</p>");
        }
        else
        {
            h.Append("<table><tr><th>Date</th><th>What</th><th class=\"n\">Orders</th><th class=\"n\">Traded</th></tr>");
            foreach (var trade in trades)
            {
                h.Append("<tr><td>").Append(trade.CompletedAt!.Value.ToString("d MMM yyyy", Plain)).Append("</td><td>").Append(KindName(trade.Kind)).Append("</td><td class=\"n\">").Append(trade.Orders).Append("</td><td class=\"n\">").Append(Usd(trade.Notional)).Append("</td></tr>");
            }

            h.Append("</table>");
        }

        h.Append("</div><div><h2>Tax position</h2>");
        if (taxes is null || !taxes.Taxable)
        {
            h.Append("<p>").Append(E(taxes?.NotTaxableReason ?? "No tax lots are kept for this account.")).Append("</p>");
        }
        else
        {
            h.Append("<table>");
            Row(h, "Cost of what is held", Usd(taxes.CostUsd));
            Row(h, "Value of what is held", Usd(taxes.ValueUsd));
            Row(h, "Not yet realised", SignedUsd(taxes.UnrealisedGainUsd - taxes.UnrealisedLossUsd), taxes.UnrealisedGainUsd - taxes.UnrealisedLossUsd);
            Row(h, $"Realised in {taxes.RealisedThisYear.Year}, short term", SignedUsd(taxes.RealisedThisYear.ShortTermUsd), taxes.RealisedThisYear.ShortTermUsd);
            Row(h, $"Realised in {taxes.RealisedThisYear.Year}, long term", SignedUsd(taxes.RealisedThisYear.LongTermUsd), taxes.RealisedThisYear.LongTermUsd);
            Row(h, "Losses that could still be harvested", Usd(taxes.HarvestableLossUsd));
            h.Append("</table>");
        }

        h.Append("</div></div>");

        h.Append("<div class=\"foot\">Produced by Katalepsis Orbit on ").Append(now.ToString("d MMM yyyy HH:mm", Plain)).Append(" UTC. ");
        if (account.IsDemo)
        {
            h.Append("This is an example account: the client is invented and nothing was traded for real; prices are real market prices. ");
        }

        h.Append("Changes in value are not adjusted for money paid in or out. ");
        if (feeBps > 0m)
        {
            h.Append(Plain, $"The platform fee is {feeBps:0.##} basis points a year on the account's value. ");
        }

        h.Append("Tax figures are estimates for planning, not tax advice. Figures are unaudited.</div>");
        h.Append("</div></body></html>");
        return h.ToString();
    }

    // ---------------------------------------------------------------- pieces

    private sealed record Point(DateTime AsOf, decimal NavUsd);

    private static string Chart(IReadOnlyList<Point> history, IReadOnlyList<decimal?> bitcoin, string name)
    {
        const double Width = 856,
            Height = 220,
            Left = 46,
            Bottom = 22,
            Top = 8;
        int n = history.Count;
        if (n < 2 || history[0].NavUsd <= 0m)
        {
            return "<p>Not enough history for a chart yet.</p>";
        }

        List<double> own = history.Select(s => (double)(s.NavUsd / history[0].NavUsd - 1m)).ToList();
        List<double>? benchmark = bitcoin.All(b => b is > 0m) ? bitcoin.Select(b => (double)(b!.Value / bitcoin[0]!.Value - 1m)).ToList() : null;
        double low = Math.Min(0, Math.Min(own.Min(), benchmark?.Min() ?? 0)),
            high = Math.Max(0, Math.Max(own.Max(), benchmark?.Max() ?? 0));
        if (high - low < 1e-9)
        {
            high = low + 0.01;
        }

        double span = (history[^1].AsOf - history[0].AsOf).TotalSeconds;
        double X(int i) => Left + (Width - Left) * (span <= 0 ? (double)i / (n - 1) : (history[i].AsOf - history[0].AsOf).TotalSeconds / span);
        double Y(double v) => Top + (Height - Top - Bottom) * (1 - (v - low) / (high - low));
        string Line(IReadOnlyList<double> values) => string.Join(' ', values.Select((v, i) => $"{X(i).ToString("0.#", Plain)},{Y(v).ToString("0.#", Plain)}"));

        StringBuilder s = new();
        s.Append(Plain, $"<svg viewBox=\"0 0 {Width} {Height}\" width=\"100%\" role=\"img\" aria-label=\"Change in the account's value and in bitcoin\" xmlns=\"http://www.w3.org/2000/svg\">");
        for (int g = 0; g <= 4; g++)
        {
            double value = low + (high - low) * g / 4;
            string y = Y(value).ToString("0.#", Plain);
            s.Append(Plain, $"<line x1=\"{Left}\" x2=\"{Width}\" y1=\"{y}\" y2=\"{y}\" stroke=\"#ececec\"/><text x=\"{Left - 6}\" y=\"{y}\" dy=\"3\" font-size=\"10\" fill=\"#8c8c8c\" text-anchor=\"end\">{(value * 100).ToString("0", Plain)}%</text>");
        }

        if (benchmark is not null)
        {
            s.Append(Plain, $"<polyline fill=\"none\" stroke=\"#9a9a9a\" stroke-width=\"1.4\" stroke-dasharray=\"4 3\" points=\"{Line(benchmark)}\"/>");
        }

        s.Append(Plain, $"<polyline fill=\"none\" stroke=\"#0e7f4c\" stroke-width=\"2\" points=\"{Line(own)}\"/>");
        s.Append(Plain, $"<text x=\"{Left}\" y=\"{Height - 5}\" font-size=\"10\" fill=\"#8c8c8c\">{history[0].AsOf:d MMM yyyy}</text><text x=\"{Width}\" y=\"{Height - 5}\" font-size=\"10\" fill=\"#8c8c8c\" text-anchor=\"end\">{history[^1].AsOf:d MMM yyyy}</text>");
        s.Append(Plain, $"<text x=\"{Width / 2}\" y=\"{Height - 5}\" font-size=\"10\" fill=\"#0e7f4c\" text-anchor=\"end\">— {E(name)}</text>");
        if (benchmark is not null)
        {
            s.Append(Plain, $"<text x=\"{Width / 2 + 14}\" y=\"{Height - 5}\" font-size=\"10\" fill=\"#8c8c8c\">- - Bitcoin</text>");
        }

        return s.Append("</svg>").ToString();
    }

    private static string Rules(RiaAccountRestrictions rules)
    {
        var parts = new List<string>();
        if (rules.ExcludedAssets.Count > 0)
        {
            parts.Add("without " + string.Join(", ", rules.ExcludedAssets.Select(E)));
        }

        if (rules.MaxWeights.Count > 0)
        {
            parts.Add(string.Join(", ", rules.MaxWeights.Select(c => $"{E(c.Key)} at most {(c.Value * 100m).ToString("0.#", Plain)}%")));
        }

        return string.Join("; ", parts);
    }

    private static void Tile(StringBuilder h, string label, string value, string detail, decimal? signed = null) =>
        h.Append("<div class=\"tile\"><div class=\"k\">").Append(E(label)).Append("</div><div class=\"v").Append(signed is > 0m ? " up" : signed is < 0m ? " down" : string.Empty).Append("\">").Append(value).Append("</div><div class=\"d\">").Append(detail).Append("</div></div>");

    private static void Row(StringBuilder h, string label, string value, decimal? signed = null) =>
        h.Append("<tr><td>").Append(E(label)).Append("</td><td class=\"n").Append(signed is > 0m ? " up" : signed is < 0m ? " down" : string.Empty).Append("\">").Append(value).Append("</td></tr>");

    private static string Cell(decimal? change) =>
        change is decimal c ? $"<td class=\"n {(c > 0m ? "up" : c < 0m ? "down" : string.Empty)}\">{Pct(c)}</td>" : "<td class=\"n\">–</td>";

    private static decimal? Change(decimal from, decimal to) => from <= 0m ? null : to / from - 1m;

    private static string Usd(decimal value) => "$" + value.ToString("#,##0", Plain);

    private static string SignedUsd(decimal value) => (value < 0m ? "−$" : value > 0m ? "+$" : "$") + Math.Abs(value).ToString("#,##0", Plain);

    private static string Price(decimal value) => "$" + value.ToString(value >= 100m ? "#,##0.00" : value >= 1m ? "0.0000" : "0.000000", Plain);

    private static string Pct(decimal? value) => value is decimal v ? (v > 0m ? "+" : v < 0m ? "−" : string.Empty) + (Math.Abs(v) * 100m).ToString("0.0", Plain) + "%" : "–";

    private static string Share(decimal value) => (value * 100m).ToString("0.0", Plain) + "%";

    private static string Points(decimal value) => (value > 0m ? "+" : value < 0m ? "−" : string.Empty) + (Math.Abs(value) * 100m).ToString("0.0", Plain) + " pp";

    private static string TypeName(RiaAccountType type) =>
        type switch
        {
            RiaAccountType.Ira => "IRA",
            RiaAccountType.Joint => "Joint account",
            RiaAccountType.Trust => "Trust",
            RiaAccountType.Entity => "Entity",
            RiaAccountType.House => "House account",
            _ => "Individual",
        };

    private static string KindName(ProposalKind kind) =>
        kind switch
        {
            ProposalKind.InitialInvestment => "First investment",
            ProposalKind.Liquidation => "Sale of everything",
            ProposalKind.TaxLossHarvest => "Tax-loss harvest",
            _ => "Rebalance",
        };

    private static string E(string text) => WebUtility.HtmlEncode(text);
}
