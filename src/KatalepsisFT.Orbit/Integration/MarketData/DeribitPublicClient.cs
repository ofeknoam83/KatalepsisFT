// Copied from Katalepsis Horizen.Ria/Integration/MarketData/DeribitPublicClient.cs at commit 9847e4f.
using System.Text.Json;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Sleeves;
using Microsoft.Extensions.Caching.Memory;

namespace KatalepsisFT.Orbit.Integration.MarketData;

/// <summary>
/// Deribit public API: option instruments, marks (book summary) and the DVOL volatility index. Read-only, no keys.
/// BTC and ETH options are inverse (marks in coin, converted to USD with the underlying price); other underlyings use the
/// USDC-settled linear chain. Deltas are not in the book summary, so they are computed with Black-Scholes from mark_iv.
/// </summary>
public sealed class DeribitPublicClient(IHttpClientFactory httpClientFactory, IMemoryCache cache, TimeProvider? timeProvider = null)
{
    public const string BaseUrl = "https://www.deribit.com/api/v2/public";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public Task<IReadOnlyList<OptionQuote>> GetOptionChainAsync(string underlying, CancellationToken cancellationToken)
    {
        string asset = underlying.ToUpperInvariant();
        bool inverse = asset is "BTC" or "ETH";
        string currency = inverse ? asset : "USDC";
        return PublicApi.CachedAsync<IReadOnlyList<OptionQuote>>(
            cache,
            $"ria:deribit:chain:{asset}",
            PublicApi.LiveTtl,
            async () =>
            {
                using JsonDocument instruments = await GetResultAsync(
                    $"{BaseUrl}/get_instruments?currency={currency}&kind=option&expired=false",
                    cancellationToken
                );
                using JsonDocument book = await GetResultAsync(
                    $"{BaseUrl}/get_book_summary_by_currency?currency={currency}&kind=option",
                    cancellationToken
                );
                var marks = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (JsonElement row in book.RootElement.GetProperty("result").EnumerateArray())
                {
                    marks[row.GetProperty("instrument_name").GetString()!] = row;
                }

                DateTime now = _time.GetUtcNow().UtcDateTime;
                var quotes = new List<OptionQuote>();
                foreach (JsonElement instrument in instruments.RootElement.GetProperty("result").EnumerateArray())
                {
                    string name = instrument.GetProperty("instrument_name").GetString()!;
                    string baseCurrency = instrument.TryGetProperty("base_currency", out JsonElement b) ? b.GetString() ?? string.Empty : string.Empty;
                    if (!string.Equals(baseCurrency, asset, StringComparison.OrdinalIgnoreCase) || !marks.TryGetValue(name, out JsonElement mark))
                    {
                        continue;
                    }

                    OptionRight right = string.Equals(instrument.GetProperty("option_type").GetString(), "put", StringComparison.OrdinalIgnoreCase)
                        ? OptionRight.Put
                        : OptionRight.Call;
                    decimal strike = PublicApi.ParseDecimal(instrument.GetProperty("strike"));
                    DateTime expiry = PublicApi.FromUnixMs(instrument.GetProperty("expiration_timestamp").GetInt64());
                    decimal underlyingPrice = PublicApi.ParseNullableDecimal(mark, "underlying_price") ?? 0m;
                    decimal toUsd = inverse ? underlyingPrice : 1m;
                    decimal markPrice = (PublicApi.ParseNullableDecimal(mark, "mark_price") ?? 0m) * toUsd;
                    decimal? iv = PublicApi.ParseNullableDecimal(mark, "mark_iv") is { } ivPercent && ivPercent > 0m ? ivPercent / 100m : null;
                    decimal? delta = iv is null || underlyingPrice <= 0m
                        ? null
                        : (decimal)Math.Round(
                            BlackScholes.Delta(right, (double)underlyingPrice, (double)strike, Math.Max(0d, (expiry - now).TotalDays) / 365d, (double)iv.Value),
                            6
                        );
                    quotes.Add(
                        new OptionQuote(
                            name,
                            asset,
                            right,
                            strike,
                            expiry,
                            markPrice,
                            iv,
                            delta,
                            PublicApi.ParseNullableDecimal(mark, "bid_price") * toUsd,
                            PublicApi.ParseNullableDecimal(mark, "ask_price") * toUsd
                        )
                    );
                }

                return quotes.OrderBy(q => q.Expiry).ThenBy(q => q.Strike).ThenBy(q => q.Right).ToList();
            }
        );
    }

    /// <summary>Daily DVOL closes (as fractions: 55 → 0.55) between two instants, following the continuation token.</summary>
    public Task<IReadOnlyList<(DateTime Day, decimal Value)>> GetVolatilityIndexAsync(
        string underlying,
        DateTime start,
        DateTime end,
        CancellationToken cancellationToken
    )
    {
        string asset = underlying.ToUpperInvariant();
        return PublicApi.CachedAsync<IReadOnlyList<(DateTime Day, decimal Value)>>(
            cache,
            $"ria:deribit:dvol:{asset}:{start:yyyyMMddHH}:{end:yyyyMMddHH}",
            end.Date < _time.GetUtcNow().UtcDateTime.Date ? PublicApi.HistoryTtl : PublicApi.LiveTtl,
            async () =>
            {
                long startMs = PublicApi.ToUnixMs(start);
                long endMs = PublicApi.ToUnixMs(end);
                var points = new Dictionary<DateTime, decimal>();
                for (int page = 0; page < 50 && endMs > startMs; page++)
                {
                    using JsonDocument document = await GetResultAsync(
                        $"{BaseUrl}/get_volatility_index_data?currency={asset}&start_timestamp={startMs}&end_timestamp={endMs}&resolution=1D",
                        cancellationToken
                    );
                    JsonElement result = document.RootElement.GetProperty("result");
                    foreach (JsonElement row in result.GetProperty("data").EnumerateArray())
                    {
                        points[PublicApi.FromUnixMs(row[0].GetInt64()).Date] = PublicApi.ParseDecimal(row[4]) / 100m;
                    }

                    if (!result.TryGetProperty("continuation", out JsonElement continuation) || continuation.ValueKind != JsonValueKind.Number)
                    {
                        break;
                    }

                    long next = continuation.GetInt64();
                    if (next >= endMs)
                    {
                        break;
                    }

                    endMs = next;
                }

                return points.OrderBy(p => p.Key).Select(p => (p.Key, p.Value)).ToList();
            }
        );
    }

    private async Task<JsonDocument> GetResultAsync(string url, CancellationToken cancellationToken)
    {
        ApiResponse response = await PublicApi.GetAsync(httpClientFactory, MarketDataHttpClients.Deribit, url, cancellationToken);
        if (!response.IsSuccess)
        {
            throw new MarketDataUnavailableException(
                $"Deribit answered {(int)response.Status} for {new Uri(url).AbsolutePath}: {PublicApi.Trim(response.Body)}"
            );
        }

        JsonDocument document = JsonDocument.Parse(response.Body);
        if (!document.RootElement.TryGetProperty("result", out _))
        {
            document.Dispose();
            throw new MarketDataUnavailableException($"Deribit returned no result for {new Uri(url).AbsolutePath}.");
        }

        return document;
    }
}
