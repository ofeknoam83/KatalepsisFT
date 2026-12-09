using System.Net;
using System.Net.Http.Json;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using KatalepsisFT.Application.Screening;
using KatalepsisFT.Domain.Screening;
using KatalepsisFT.Venues.Chains;

namespace KatalepsisFT.Venues.Screening;

/// <summary>
/// What screening against sanctions lists reads from public chains: the sanctions list kept in a contract on
/// Ethereum-type chains, and the addresses that take part in a transfer. A source that fails is an error, never
/// "nothing found".
/// </summary>
public sealed partial class ChainReader(HttpClient http) : IChainReader
{
    public const string HttpClientName = "screening:chains";

    /// <summary>
    /// The contract that answers isSanctioned(address). On 8 December 2026 it answered at this address on every
    /// chain in <see cref="ListChains"/> and named an address OFAC lists; on Base it did not answer.
    /// </summary>
    public const string SanctionsListContract = "0x40C57923924B5c5c5455c48D93317139ADDaC8fb";

    /// <summary>The chains the contract is asked on, in order; the next is asked only when the one before does not answer.</summary>
    public static readonly IReadOnlyList<string> ListChains = ["Ethereum", "Arbitrum", "Optimism", "Polygon", "BNB Chain", "Avalanche"];

    /// <summary>The most addresses of one transfer that are read. A transfer with more is reported as not read completely.</summary>
    public const int MostParties = 60;

    /// <summary>
    /// A second node for looking a transaction up, run by the chain's own foundation. The usual public nodes answer
    /// an old or unknown transaction on these chains with an error instead of "not found" (seen 8 December 2026);
    /// these answered "not found" for the same hash on the same day.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> SecondNodes = new Dictionary<string, string>
    {
        ["BNB Chain"] = "https://bsc-dataseed.binance.org",
        ["Base"] = "https://mainnet.base.org",
        ["Arbitrum"] = "https://arb1.arbitrum.io/rpc",
        ["Optimism"] = "https://mainnet.optimism.io",
    };

    private const string IsSanctioned = "0xdf592f7d";
    private const string TransferEvent = "0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
    private const string ZeroAddress = "0x0000000000000000000000000000000000000000";

    // ---------------------------------------------------------------- the on-chain list

    public async Task<OnChainListAnswer> AskSanctionsListAsync(IReadOnlyCollection<string> addresses, CancellationToken cancellationToken)
    {
        List<string> asked = addresses.Where(a => EvmAddress().IsMatch(a)).Select(a => a.ToLowerInvariant()).Distinct().ToList();
        if (asked.Count == 0)
        {
            return new OnChainListAnswer(ListChains[0], new HashSet<string>());
        }

        string? failure = null;
        foreach (EvmChain chain in ListChains.Select(name => ChainData.EvmChains.First(c => c.Name == name)))
        {
            try
            {
                JsonElement answers = await PostAsync(chain.RpcUrl, ListCalls(asked), chain.Name, cancellationToken);
                return new OnChainListAnswer(chain.Name, ParseListed(answers, asked));
            }
            catch (ScreeningException e)
            {
                failure ??= e.Message;
            }
        }

        throw new ScreeningException($"No chain's node answered ({failure})");
    }

    public static List<object> ListCalls(IReadOnlyList<string> addresses) =>
        addresses.Select((address, i) => PoolPositions.EthCall(i, SanctionsListContract, IsSanctioned + address[2..].ToLowerInvariant().PadLeft(64, '0'))).ToList();

    private static readonly string No = "0x" + new string('0', 64);
    private static readonly string Yes = "0x" + new string('0', 63) + "1";

    /// <summary>The addresses the contract named. Every address must have a yes or a no: an answer short of that is an error.</summary>
    public static IReadOnlySet<string> ParseListed(JsonElement answers, IReadOnlyList<string> addresses)
    {
        if (answers.ValueKind != JsonValueKind.Array)
        {
            throw new ScreeningException("the node did not answer the question");
        }

        Dictionary<int, JsonElement> byId = answers.EnumerateArray().Where(a => a.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.Number).ToDictionary(a => a.GetProperty("id").GetInt32());
        HashSet<string> listed = [];
        for (int i = 0; i < addresses.Count; i++)
        {
            if (!byId.TryGetValue(i, out JsonElement answer) || !answer.TryGetProperty("result", out JsonElement result) || result.ValueKind != JsonValueKind.String || result.GetString()!.Length != 66)
            {
                throw new ScreeningException("the node gave no answer for one of the addresses");
            }

            // A yes or a no is a word of zeros that ends in 1 or 0. Anything else is not an answer, and must not read as "no".
            string word = result.GetString()!;
            if (word == Yes)
            {
                listed.Add(addresses[i].ToLowerInvariant());
            }
            else if (word != No)
            {
                throw new ScreeningException("the node gave an answer that is neither yes nor no for one of the addresses");
            }
        }

        return listed;
    }

    // ---------------------------------------------------------------- transfers

    public async Task<TransferParties?> ReadTransferAsync(ScreeningNetwork network, string hash, CancellationToken cancellationToken)
    {
        if (network == ScreeningNetwork.Evm)
        {
            return await ReadEvmTransferAsync(hash, cancellationToken);
        }

        // Bitcoin and Tron write a hash the same way, so each is asked. "Not found" is only said when both said so.
        string plain = hash.ToLowerInvariant();
        (TransferParties? bitcoin, string? bitcoinFailed) = await TryAsync(() => ReadBitcoinTransferAsync(plain, cancellationToken));
        if (bitcoin is not null)
        {
            return bitcoin;
        }

        (TransferParties? tron, string? tronFailed) = await TryAsync(() => ReadTronTransferAsync(plain, cancellationToken));
        if (tron is not null)
        {
            return tron;
        }

        return (bitcoinFailed ?? tronFailed) is { } failed ? throw new ScreeningException($"The transaction was not found, and one source could not be asked: {failed}") : null;
    }

    private static async Task<(TransferParties? Found, string? Failed)> TryAsync(Func<Task<TransferParties?>> read)
    {
        try
        {
            return (await read(), null);
        }
        catch (ScreeningException e) when (!e.Refused)
        {
            return (null, e.Message);
        }
    }

    private async Task<TransferParties?> ReadEvmTransferAsync(string hash, CancellationToken cancellationToken)
    {
        object[] calls =
        [
            new { jsonrpc = "2.0", id = 0, method = "eth_getTransactionByHash", @params = new object[] { hash } },
            new { jsonrpc = "2.0", id = 1, method = "eth_getTransactionReceipt", @params = new object[] { hash } },
        ];
        // Nothing in a hash says which chain it is on, so every chain is asked at once.
        (EvmChain Chain, (IReadOnlyList<TransferParty> Parties, bool Complete, string? Unread)? Found, string? Failed)[] answers = await Task.WhenAll(
            ChainData.EvmChains.Select(async chain =>
            {
                try
                {
                    return (chain, await AskAsync(chain.RpcUrl), (string?)null);
                }
                catch (ScreeningException first) when (!first.Refused)
                {
                    if (!SecondNodes.TryGetValue(chain.Name, out string? second))
                    {
                        return (chain, null, $"{chain.Name}: {first.Message}");
                    }

                    try
                    {
                        return (chain, await AskAsync(second), null);
                    }
                    catch (ScreeningException again) when (!again.Refused)
                    {
                        return (chain, null, $"{chain.Name}: {again.Message}");
                    }
                }

                async Task<(IReadOnlyList<TransferParty> Parties, bool Complete, string? Unread)?> AskAsync(string url) => ParseEvmTransfer(await PostAsync(url, calls, "the node", cancellationToken));
            })
        );
        if (answers.FirstOrDefault(a => a.Found is not null) is { Found: { } transfer } on)
        {
            return new TransferParties(ScreeningNetwork.Evm, on.Chain.Name, transfer.Parties, transfer.Complete, transfer.Unread);
        }

        // "Not found" is only said when every chain said so: the transaction may be on the one that did not answer.
        List<string> failed = answers.Where(a => a.Failed is not null).Select(a => a.Failed!).ToList();
        return failed.Count > 0
            ? throw new ScreeningException($"The transaction is not on the chains that answered, and {failed.Count} of {answers.Length} could not be asked ({string.Join("; ", failed)}).")
            : null;
    }

    /// <summary>
    /// The addresses of a transaction from a node's two answers about it: who sent it, what it was sent to, and both
    /// sides of every token transfer it caused. Null when the node does not know the transaction.
    /// A plain send and a token transfer are read completely. Any other call of a contract may pass the chain's own
    /// coin on to addresses that appear in no event, and the public nodes do not trace calls, so it is reported as
    /// not read completely. A plain send to a contract that forwards what it receives is read as a send to that contract.
    /// </summary>
    public static (IReadOnlyList<TransferParty> Parties, bool Complete, string? Unread)? ParseEvmTransfer(JsonElement answers)
    {
        if (answers.ValueKind != JsonValueKind.Array)
        {
            throw new ScreeningException("the node refused the question.");
        }

        JsonElement? Result(int id)
        {
            foreach (JsonElement answer in answers.EnumerateArray())
            {
                if (answer.TryGetProperty("id", out JsonElement number) && number.ValueKind == JsonValueKind.Number && number.GetInt32() == id)
                {
                    return answer.TryGetProperty("result", out JsonElement result) ? result : throw new ScreeningException("the node refused the question.");
                }
            }

            throw new ScreeningException("the node left a question unanswered.");
        }

        // A node that does not know the transaction is not asked for more: some refuse the second question about a hash they do not know.
        JsonElement transaction = Result(0)!.Value;
        if (transaction.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        JsonElement receipt = Result(1)!.Value;

        if (receipt.ValueKind != JsonValueKind.Object)
        {
            throw new ScreeningException("This transaction is not confirmed yet, so what it moved is not known. Check it again once it is.", refused: true);
        }

        Parties parties = new();
        parties.Add(Text(transaction, "from"), "Sender");
        parties.Add(Text(transaction, "to"), "Recipient");
        parties.Add(Text(receipt, "contractAddress"), "Contract created");
        string? input = Text(transaction, "input");
        bool plainSend = input is "0x" or "";
        // transfer(to, amount) and transferFrom(from, to, amount): the token's event names both sides.
        bool tokenTransfer = input is not null && (input.StartsWith("0xa9059cbb", StringComparison.OrdinalIgnoreCase) || input.StartsWith("0x23b872dd", StringComparison.OrdinalIgnoreCase));
        if (!plainSend && !tokenTransfer)
        {
            parties.NotAll("This transaction calls a contract, and coins the contract passed on inside the call cannot be read from the public nodes.");
        }

        if (receipt.TryGetProperty("logs", out JsonElement logs) && logs.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement log in logs.EnumerateArray())
            {
                // A token transfer names its two sides in the second and third topics. Tokens that are single items put a fourth topic; the sides are the same.
                if (log.TryGetProperty("topics", out JsonElement topics) && topics.ValueKind == JsonValueKind.Array && topics.GetArrayLength() >= 3 && topics[0].GetString() == TransferEvent)
                {
                    parties.Add(PoolPositions.AddressOf(topics[1].GetString()!), "Token sender");
                    parties.Add(PoolPositions.AddressOf(topics[2].GetString()!), "Token recipient");
                }
            }
        }

        return parties.Result();
    }

    private async Task<TransferParties?> ReadBitcoinTransferAsync(string hash, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, $"{ChainData.BitcoinApiUrl}/tx/{hash}");
        (_, JsonElement? answer) = await SendAsync(request, "Bitcoin", cancellationToken, notFound: [HttpStatusCode.NotFound, HttpStatusCode.BadRequest]);
        if (answer is not { } transaction)
        {
            return null;
        }

        (IReadOnlyList<TransferParty> parties, bool complete, string? unread) = ParseBitcoinTransfer(transaction);
        return new TransferParties(ScreeningNetwork.Bitcoin, "Bitcoin", parties, complete, unread);
    }

    /// <summary>The addresses coins came from and went to. An output that pays no address (data, or a raw script) has none to check.</summary>
    public static (IReadOnlyList<TransferParty> Parties, bool Complete, string? Unread) ParseBitcoinTransfer(JsonElement transaction)
    {
        if (!transaction.TryGetProperty("vin", out JsonElement inputs) || !transaction.TryGetProperty("vout", out JsonElement outputs) || inputs.ValueKind != JsonValueKind.Array || outputs.ValueKind != JsonValueKind.Array)
        {
            throw new ScreeningException("Bitcoin answered with something unreadable.");
        }

        Parties parties = new();
        foreach (JsonElement input in inputs.EnumerateArray())
        {
            if (input.TryGetProperty("prevout", out JsonElement spent) && spent.ValueKind == JsonValueKind.Object)
            {
                parties.Add(Text(spent, "scriptpubkey_address"), "Sender");
            }
        }

        foreach (JsonElement output in outputs.EnumerateArray())
        {
            parties.Add(Text(output, "scriptpubkey_address"), "Recipient");
        }

        return parties.Result();
    }

    private async Task<TransferParties?> ReadTronTransferAsync(string hash, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, $"{ChainData.TronApiUrl}/wallet/gettransactionbyid") { Content = JsonContent.Create(new { value = hash, visible = true }) };
        (_, JsonElement? answer) = await SendAsync(request, "Tron", cancellationToken);
        return answer is { } transaction && ParseTronTransfer(transaction) is { } transfer ? new TransferParties(ScreeningNetwork.Tron, "Tron", transfer.Parties, transfer.Complete, transfer.Unread) : null;
    }

    /// <summary>
    /// The addresses of a Tron transaction; null when Tron does not know it (it answers with an empty object). A plain
    /// send and a token transfer are read completely. Any other call of a contract may move tokens between addresses
    /// that are not in the transaction itself, so it is reported as not read completely.
    /// </summary>
    public static (IReadOnlyList<TransferParty> Parties, bool Complete, string? Unread)? ParseTronTransfer(JsonElement transaction)
    {
        if (transaction.ValueKind != JsonValueKind.Object)
        {
            throw new ScreeningException("Tron answered with something unreadable.");
        }

        if (!transaction.TryGetProperty("raw_data", out JsonElement raw))
        {
            return null;
        }

        if (!raw.TryGetProperty("contract", out JsonElement contracts) || contracts.ValueKind != JsonValueKind.Array || contracts.GetArrayLength() == 0)
        {
            throw new ScreeningException("Tron answered with something unreadable.");
        }

        Parties parties = new();
        foreach (JsonElement contract in contracts.EnumerateArray())
        {
            string type = Text(contract, "type") ?? string.Empty;
            if (!contract.TryGetProperty("parameter", out JsonElement parameter) || !parameter.TryGetProperty("value", out JsonElement value))
            {
                throw new ScreeningException("Tron answered with something unreadable.");
            }

            parties.Add(Text(value, "owner_address"), "Sender");
            parties.Add(Text(value, "to_address"), "Recipient");
            parties.Add(Text(value, "contract_address"), "Contract called");
            string data = Text(value, "data") ?? string.Empty;
            if (type == "TriggerSmartContract" && data.StartsWith("a9059cbb", StringComparison.OrdinalIgnoreCase) && data.Length >= 8 + 64)
            {
                // transfer(to, amount)
                parties.Add(TronAddress(data.Substring(8, 64)), "Token recipient");
            }
            else if (type == "TriggerSmartContract" && data.StartsWith("23b872dd", StringComparison.OrdinalIgnoreCase) && data.Length >= 8 + 128)
            {
                // transferFrom(from, to, amount)
                parties.Add(TronAddress(data.Substring(8, 64)), "Token sender");
                parties.Add(TronAddress(data.Substring(72, 64)), "Token recipient");
            }
            else if (type is not ("TransferContract" or "TransferAssetContract"))
            {
                parties.NotAll("This transaction calls a contract, and what the contract moved inside the call is not read.");
            }
        }

        return parties.Result();
    }

    /// <summary>A Tron address as people write it, from the 32-byte word a contract call carries it in.</summary>
    public static string TronAddress(string word)
    {
        byte[] payload = new byte[21];
        payload[0] = 0x41;
        Convert.FromHexString(word[^40..]).CopyTo(payload, 1);
        byte[] check = SHA256.HashData(SHA256.HashData(payload));
        byte[] full = [.. payload, .. check[..4]];
        const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        BigInteger number = new(full, isUnsigned: true, isBigEndian: true);
        Stack<char> digits = new();
        while (number > 0)
        {
            number = BigInteger.DivRem(number, 58, out BigInteger remainder);
            digits.Push(alphabet[(int)remainder]);
        }

        return new string(digits.ToArray());
    }

    /// <summary>The addresses of one transfer, each once with every part it plays, up to <see cref="MostParties"/>.</summary>
    private sealed class Parties
    {
        private readonly List<(string Address, List<string> Roles)> _found = [];
        private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);
        private string? _unread;

        public void Add(string? address, string role)
        {
            if (string.IsNullOrWhiteSpace(address) || address.Equals(ZeroAddress, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string key = SanctionedAddress.KeyOf(address);
            if (_index.TryGetValue(key, out int at))
            {
                if (!_found[at].Roles.Contains(role))
                {
                    _found[at].Roles.Add(role);
                }
            }
            else if (_found.Count >= MostParties)
            {
                _unread = $"This transfer touches more addresses than are read ({MostParties}).";
            }
            else
            {
                _index[key] = _found.Count;
                _found.Add((address, [role]));
            }
        }

        /// <summary>Says that the transfer may involve addresses that could not be read, and why.</summary>
        public void NotAll(string why) => _unread ??= why;

        public (IReadOnlyList<TransferParty> Parties, bool Complete, string? Unread) Result() => (_found.Select(p => new TransferParty(p.Address, string.Join(", ", p.Roles))).ToList(), _unread is null, _unread);
    }

    // ---------------------------------------------------------------- plumbing

    private static string? Text(JsonElement element, string name) => element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private async Task<JsonElement> PostAsync(string url, object body, string what, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        (_, JsonElement? answer) = await SendAsync(request, what, cancellationToken);
        return answer!.Value;
    }

    /// <returns>The answer, or none when the source answered with one of the <paramref name="notFound"/> statuses.</returns>
    private async Task<(HttpStatusCode Status, JsonElement? Answer)> SendAsync(HttpRequestMessage request, string what, CancellationToken cancellationToken, HttpStatusCode[]? notFound = null)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", "KatalepsisFT");
        HttpStatusCode status;
        string text;
        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
            status = response.StatusCode;
            text = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ScreeningException($"{what} did not answer.");
        }

        if (notFound?.Contains(status) == true)
        {
            return (status, null);
        }

        if ((int)status is < 200 or >= 300)
        {
            throw new ScreeningException($"{what} answered with HTTP {(int)status}.");
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            return (status, document.RootElement.Clone());
        }
        catch (JsonException)
        {
            throw new ScreeningException($"{what} answered with something unreadable.");
        }
    }

    [GeneratedRegex("^0x[0-9a-fA-F]{40}$")]
    private static partial Regex EvmAddress();
}
