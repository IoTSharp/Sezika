using System.Net;
using System.Text;
using System.Text.Json;

namespace Sezika.RepositoryTrainer;

internal static class OpenIntent
{
    private const string Dataset = "snipsco/nlu-benchmark";
    private const string Revision = "b86ac7f1577868c42158d0dec77db50956046696";
    private const string Folder = "2017-06-custom-intent-engines";
    private const string Origin = "https://raw.githubusercontent.com/" + Dataset + "/" + Revision + "/";
    private static readonly UTF8Encoding Strict = new(false, true);
    private sealed record Intent(string Name, string Text, int Bytes, string Sha)
    {
        internal string FileName => $"{Folder}/{Name}/train_{Name}_full.json";
    }
    private static readonly Intent[] Labels =
    [
        new("AddToPlaylist", "Add music to a playlist", 833810, "fee1b4645352e70ed8a40f1f87c3b53fc3bf75f8ebc82252a22b82c107e75b01"),
        new("BookRestaurant", "Reserve a table at a restaurant", 980018, "7677e82cd6e9a8191f0a4502568c786278c984900b4796d3628e46f1abf73ef4"),
        new("GetWeather", "Ask about the weather", 743646, "86f414b2ad8a993134d85d16e25e5d337beae47cef993c0af2a5f440405c60f6"),
        new("PlayMusic", "Play music", 675343, "901ddbe9781d1fdb8196e789c543f80df3d29ca6e237da64947905adcc0312e4"),
        new("RateBook", "Give a book a rating", 506364, "bb43e4b74134300d5766f6b420d0357a63402987a225f6dc92c806c9c040ce04"),
        new("SearchCreativeWork", "Find a creative work", 292392, "87b3432de48c71c205aa5238b41d9e3f2d70bdfcd0bea2427544fb9e4bd5e5bb"),
        new("SearchScreeningEvent", "Find a cinema screening or showtime", 364989, "5447e9440c02e2fb08c3ae16b9f58a4d1332b4bc77fd34691402b02aa4399765")
    ];
    private sealed record Example(Intent Label, int Number, string RawSha, string Text, string Family);

    internal static async Task<TrainingRow[]> CollectAsync(string freshRoot, RunBudget budget)
    {
        budget.Check();
        var tiny = new List<Example>();
        Parse("""{"AddToPlaylist":[{"data":[{"text":"one "},{"text":"song"}]}]}"""u8.ToArray(),
            Labels[0], tiny, TextWriter.Null, budget, true);
        if (tiny.Count != 1 || tiny[0].Text != "one song") throw new InvalidDataException("Snips parser probe failed.");
        var root = Data.Within(freshRoot, "snipsco");
        if (Directory.Exists(root)) throw new IOException("Fresh Snips archive required.");
        Directory.CreateDirectory(root);
        using var ledger = new StreamWriter(new FileStream(Data.Within(root, "rows.tsv"), FileMode.CreateNew), Strict);
        using var manifest = new StreamWriter(new FileStream(Data.Within(root, "assets.tsv"), FileMode.CreateNew), Strict);
        ledger.WriteLine("intent\trow\tobject_sha256\tdecision");
        manifest.WriteLine("url\tbytes\tsha256\tlicense");
        using var direct = Client(false);
        using var proxy = Client(true);
        async Task<byte[]> Fetch(string path, int size, string sha)
        {
            budget.Check();
            var url = Origin + path;
            Console.WriteLine($"Snips reading {path} ({size} bytes)");
            byte[] bytes;
            try { bytes = await Get(direct, url, budget); }
            catch (Exception error) when ((error is HttpRequestException or TaskCanceledException) && !budget.Token.IsCancellationRequested)
            {
                budget.Check();
                await Task.Delay(350, budget.Token);
                Console.WriteLine("Snips retrying this file once through loopback proxy.");
                bytes = await Get(proxy, url, budget);
            }
            if (bytes.Length != size || Data.Hash(bytes) != sha)
                throw new InvalidDataException($"Snips content identity differs for {path}.");
            var dest = Data.Within(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            await using (var stream = new FileStream(dest, FileMode.CreateNew))
                await stream.WriteAsync(bytes, budget.Token);
            if (Data.FileHash(dest, budget) != sha) throw new IOException("Snips archive readback differs.");
            manifest.WriteLine($"{url}\t{size}\t{sha}\tCC0-1.0");
            return bytes;
        }

        await Fetch("LICENSE", 6555, "36ffd9dc085d529a7e60e1276d73ae5a030b020313e6c5408593a6ae2af39673");
        await Fetch("README.md", 2376, "1b9d7e36688231152b789a0d1a323d028fc9387e72e7de84abcdc718181f965b");
        await Fetch(Folder + "/README.md", 5087, "62485a4a7bf268983cc100ce5c684d9474328dd5f468e900cfe1527844a0214c");
        var rows = new List<Example>();
        foreach (var intent in Labels)
        {
            var bytes = await Fetch(intent.FileName, intent.Bytes, intent.Sha);
            Parse(bytes, intent, rows, ledger, budget);
        }
        var families = new Dictionary<string, Example>(StringComparer.Ordinal);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            budget.Check();
            if (!families.TryAdd(row.Family, row) && families[row.Family].Label != row.Label)
                conflicts.Add(row.Family);
        }
        var selected = new List<TrainingRow>(5880);
        var counts = new Dictionary<(string Intent, string Split), int>();
        foreach (var row in rows.OrderBy(x => x.Family, StringComparer.Ordinal))
        {
            budget.Check();
            var split = Convert.ToInt32(row.Family[..4], 16) % 5 == 0 ? "development" : "train";
            var key = (row.Label.Name, split);
            var n = counts.GetValueOrDefault(key);
            var decision = conflicts.Contains(row.Family) ? "conflict" :
                families[row.Family] != row ? "duplicate" :
                n >= (split == "train" ? 700 : 140) ? "cap_" + split : split;
            ledger.WriteLine($"{row.Label.Name}\t{row.Number}\t{row.RawSha}\t{decision}");
            if (decision != split) continue;
            counts[key] = n + 1;
            var order = Labels.OrderBy(x => Data.Hash("snips-order-v1\n" + row.Family + "\n" + x.Name), StringComparer.Ordinal).ToArray();
            var id = "snips-" + Data.Hash(Revision + "/" + row.Label.FileName + "#" + row.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var value = new TrainingRow(id, row.Family, row.Family, split, "en", MarkerQuestionType.Choice, row.Text,
                "Which intent best matches the user's request?",
                order.Select(x => new TrainingCandidate(x.Name, x.Text)).ToArray(),
                order.Select(x => x == row.Label ? 1f : 0f).ToArray(), row.RawSha, row.Number)
            {
                Source = new(Dataset, Revision, row.Label.FileName, row.Label.Sha, "train", row.Number)
            };
            Corpus.Validate(value);
            selected.Add(value);
        }
        if (counts.Count != Labels.Length * 2) throw new InvalidDataException("Snips intent or derived split empty.");
        Console.WriteLine($"Snips decoded={rows.Count},families={families.Count},conflicts={conflicts.Count},selected={selected.Count}");
        return selected.ToArray();
    }

    private static HttpClient Client(bool useProxy) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = useProxy,
        Proxy = useProxy ? new WebProxy("http://127.0.0.1:7890") : null
    }) { MaxResponseContentBufferSize = 1_048_576, Timeout = TimeSpan.FromSeconds(25) };

    private static async Task<byte[]> Get(HttpClient client, string url, RunBudget budget)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseContentRead, budget.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(budget.Token);
    }

    private static void Parse(byte[] bytes, Intent intent, List<Example> rows, TextWriter ledger, RunBudget budget, bool probe = false)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 10 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject ||
            !reader.Read() || reader.TokenType != JsonTokenType.PropertyName || reader.GetString() != intent.Name ||
            !reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException("Snips root or intent differs.");
        for (var i = 1; i <= 3001; i++)
        {
            budget.Check();
            if (!reader.Read()) throw new InvalidDataException("Snips missing array end.");
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                if (i == 1 || !reader.Read() || reader.TokenType != JsonTokenType.EndObject || reader.Read())
                    throw new InvalidDataException("Snips unexpected root data.");
                if (!probe) Console.WriteLine($"Snips {intent.Name} physical records={i - 1}");
                return;
            }
            if (reader.TokenType != JsonTokenType.StartObject || i > 3000)
                throw new InvalidDataException("Snips record type or item limit differs.");
            var start = checked((int)reader.TokenStartIndex);
            reader.Skip();
            var raw = bytes.AsSpan(start, checked((int)reader.BytesConsumed) - start);
            var sha = Data.Hash(raw);
            // PlayMusic mixes encodings. Never repair text by guessing a code page.
            try { _ = Strict.GetCharCount(raw); }
            catch (DecoderFallbackException)
            {
                ledger.WriteLine($"{intent.Name}\t{i}\t{sha}\tinvalid_utf8");
                continue;
            }
            using var doc = JsonDocument.Parse(bytes.AsMemory(start, raw.Length));
            var parts = doc.RootElement.GetProperty("data");
            if (parts.GetArrayLength() is < 1 or > 128) throw new InvalidDataException("Snips segment count differs.");
            var text = new StringBuilder();
            foreach (var part in parts.EnumerateArray())
            {
                budget.Check();
                text.Append(part.GetProperty("text").GetString() ?? throw new InvalidDataException("Missing Snips segment."));
            }
            var state = text.ToString();
            var key = new string(state.Normalize(NormalizationForm.FormKC).ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
            if (key.Length == 0 || state.Length > 4096 || state.Contains('\uFFFD'))
            {
                ledger.WriteLine($"{intent.Name}\t{i}\t{sha}\tinvalid_text");
                continue;
            }
            rows.Add(new(intent, i, sha, state, Data.Hash(key)));
        }
        throw new InvalidDataException("Snips row bound exceeded.");
    }
}
