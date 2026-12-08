using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using KatalepsisFT.Application.Screening;

namespace KatalepsisFT.Venues.Screening;

/// <summary>
/// The addresses on the Specially Designated Nationals list of the US Treasury's Office of Foreign Assets Control,
/// read from the two files it publishes: the list itself, and the file that carries on the remarks of entries whose
/// remarks did not fit. An entry's addresses are in its remarks, so both files are needed to read them all.
/// </summary>
public sealed partial class OfacSdnList(HttpClient http) : ISanctionsListSource
{
    public const string HttpClientName = "screening:ofac";
    public const string ListUrl = "https://www.treasury.gov/ofac/downloads/sdn.csv";
    public const string RemarksUrl = "https://www.treasury.gov/ofac/downloads/sdn_comments.csv";

    /// <summary>The list has had thousands of entries for decades; far fewer means the file is not the list.</summary>
    private const int FewestEntries = 5000;

    public string Name => "OFAC SDN";

    public async Task<IReadOnlyList<ListedAddress>> LoadAsync(CancellationToken cancellationToken)
    {
        string list = await GetAsync(ListUrl, cancellationToken);
        string remarks = await GetAsync(RemarksUrl, cancellationToken);
        return Parse(list, remarks);
    }

    /// <param name="list">sdn.csv: number, name, type, programme and, in the twelfth field, remarks.</param>
    /// <param name="remarks">sdn_comments.csv: number, and the text that carries straight on from that entry's remarks.</param>
    public static IReadOnlyList<ListedAddress> Parse(string list, string remarks, int fewestEntries = FewestEntries)
    {
        Dictionary<string, StringBuilder> more = [];
        foreach (List<string> row in Rows(remarks))
        {
            if (row.Count >= 2 && int.TryParse(row[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                string number = row[0].Trim();
                if (!more.TryGetValue(number, out StringBuilder? text))
                {
                    more[number] = text = new StringBuilder();
                }

                text.Append(row[1]);
            }
        }

        // Addresses are in the remarks, and long remarks carry on in this file. Without it the list would load, shorter, and nothing would say so.
        if (more.Count == 0)
        {
            throw new ScreeningException("OFAC answered with a file of continued remarks that has none in it, so the list cannot be read completely.");
        }

        List<ListedAddress> addresses = [];
        int entries = 0;
        foreach (List<string> row in Rows(list))
        {
            if (row.Count < 12 || !int.TryParse(row[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int number))
            {
                continue;
            }

            entries++;
            // The second file starts where the first was cut, sometimes in the middle of a word, so nothing goes between them.
            string text = more.TryGetValue(row[0].Trim(), out StringBuilder? rest) ? row[11] + rest : row[11];
            foreach (Match match in DigitalCurrencyAddress().Matches(text))
            {
                string address = match.Groups[2].Value.TrimEnd('.');
                if (address.Length is >= 20 and <= 128)
                {
                    addresses.Add(new ListedAddress(match.Groups[1].Value, address, row[1].Trim(), number, Value(row[3])));
                }
            }
        }

        if (entries < fewestEntries)
        {
            throw new ScreeningException($"OFAC answered with a file of {entries} entries, which is not the list.");
        }

        return addresses;
    }

    /// <summary>OFAC writes "-0-" for an empty field, and several programmes as "A] [B".</summary>
    private static string? Value(string field) => field.Trim() is { Length: > 0 } value && value != "-0-" ? value.Replace("] [", ", ", StringComparison.Ordinal) : null;

    /// <summary>The rows of a comma-separated file whose text fields are in double quotes, a quote inside a field being written twice.</summary>
    public static IEnumerable<List<string>> Rows(string text)
    {
        List<string> row = [];
        StringBuilder field = new();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    field.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == ',')
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (c == '\n')
            {
                row.Add(field.ToString());
                field.Clear();
                yield return row;
                row = [];
            }
            else if (c != '\r')
            {
                field.Append(c);
            }
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            yield return row;
        }
    }

    private async Task<string> GetAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "KatalepsisFT");
            using HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new ScreeningException($"OFAC answered with HTTP {(int)response.StatusCode}.");
            }

            // The files are plain Latin text; names with accents are the only thing the choice of encoding touches.
            return Encoding.Latin1.GetString(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ScreeningException("OFAC did not answer.");
        }
    }

    /// <summary>In an entry's remarks: "Digital Currency Address - XBT 1abc…;" with the currency's code before the address.</summary>
    [GeneratedRegex(@"Digital Currency Address\s*-\s*([A-Za-z0-9.$]{2,20})\s+([^;\s]+)")]
    private static partial Regex DigitalCurrencyAddress();
}
