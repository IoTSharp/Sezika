using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sezika.RepositoryTrainer;

internal static class OpenReasoning
{
    private const string Dataset = "google-deepmind/AQuA";
    private const string Revision = "26b64ed1f22208c6742f47df547dfd65088ec30d";
    private const string BaseUrl = "https://raw.githubusercontent.com/" + Dataset + "/" + Revision + "/";
    private sealed record Asset(string Name, int Bytes, string Sha256);

    private static readonly Asset License = new("LICENSE", 552,
        "189bff4f09eccdbc1790f7a9085ddd031ddf050f27929608fa4ba8a57e14a7c3");
    private static readonly Asset Readme = new("README.md", 1812,
        "4270cf923e3cdee73e5a9ce049f30b9b13dd7a02c014f9832cc4947168fea1be");
    private static readonly Asset Dev = new("dev.json", 132008,
        "4a52301d8a49ae0b286f8e697f9c5da1b109b247b825b47b4c6de34312dceec5");
    private static readonly Asset Train = new("train.json", 47570935,
        "35b70c7cb1660c34d302bb932dfd3656ce3d05e8c982c797767fec31d7d1e0ba");

    internal static async Task<TrainingRow[]> CollectAsync(string freshRoot, RunBudget budget)
    {
        budget.Check();
        var root = Data.Within(freshRoot, "aqua");
        if (!Directory.Exists(freshRoot) || Directory.Exists(root))
            throw new IOException("AQuA needs a fresh output directory.");
        Directory.CreateDirectory(root);
        await DownloadAsync(root, License, budget);
        await DownloadAsync(root, Readme, budget);
        await DownloadAsync(root, Dev, budget);

        var rows = new List<TrainingRow>(6000);
        var families = new HashSet<string>(StringComparer.Ordinal);
        using var ledger = new StreamWriter(new FileStream(Data.Within(root, "derivation.tsv"), FileMode.CreateNew),
            new UTF8Encoding(false));
        ledger.WriteLine("file\trow\tline_sha256\tfamily\taction");
        // All development templates are reserved before looking at any training label.
        ReadSplit(root, Dev, 1000, 1000, families, rows, ledger, budget);
        await DownloadAsync(root, Train, budget);
        ReadSplit(root, Train, 97467, 5000, families, rows, ledger, budget);
        return rows.ToArray();
    }

    private static async Task DownloadAsync(string root, Asset asset, RunBudget budget)
    {
        var path = Data.Within(root, asset.Name);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            budget.Check();
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = attempt == 1,
                Proxy = attempt == 1 ? new System.Net.WebProxy("http://127.0.0.1:7890") : null
            };
            using var client = new HttpClient(handler)
            {
                MaxResponseContentBufferSize = asset.Bytes,
                Timeout = TimeSpan.FromSeconds(attempt == 0 ? 15 : 90)
            };
            Console.WriteLine($"AQuA fetch {asset.Name} bytes={asset.Bytes} attempt={attempt + 1}/2");
            byte[] data;
            try
            {
                data = await client.GetByteArrayAsync(BaseUrl + asset.Name, budget.Token);
            }
            catch (Exception error) when (attempt == 0 && !budget.Token.IsCancellationRequested &&
                error is HttpRequestException or OperationCanceledException or IOException)
            {
                budget.Check();
                await Task.Delay(500, budget.Token);
                continue;
            }
            budget.Check();
            if (data.Length != asset.Bytes || Data.Hash(data) != asset.Sha256)
                throw new InvalidDataException($"AQuA {asset.Name} differs from the pinned source.");
            await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await stream.WriteAsync(data, budget.Token);
            if (Data.FileHash(path, budget) != asset.Sha256)
                throw new InvalidDataException($"AQuA {asset.Name} readback failed.");
            return;
        }
        throw new IOException("AQuA download attempt limit reached.");
    }

    private static void ReadSplit(string root, Asset asset, int maxRows, int maxAccepted, HashSet<string> families,
        List<TrainingRow> rows, TextWriter ledger, RunBudget budget)
    {
        bool dev = asset == Dev;
        string split = dev ? "development" : "train";
        int accepted = 0, physical = 0;
        using var reader = new StreamReader(Data.Within(root, asset.Name), new UTF8Encoding(false, true), false);
        for (int line = 1; line <= maxRows; line++)
        {
            budget.Check();
            var text = reader.ReadLine();
            if (text is null) break;
            if (text.Length is 0 or > 262144) throw new InvalidDataException("AQuA physical line bound.");
            physical++;
            var hash = Data.Hash(text);
            var item = JsonSerializer.Deserialize(text, AlgebraJson.Default.AlgebraItem)
                ?? throw new InvalidDataException("Missing AQuA object.");
            var question = item.Question?.Trim() ?? "";
            // Ignore case, digits, spaces and punctuation for conservative template isolation.
            var template = new string(question.Where(char.IsLetter).ToArray()).ToUpperInvariant();
            var family = Data.Hash(Dataset + "\n" + template);
            string action;
            if (template.Length == 0) action = "no_text_template";
            else if (!families.Add(family)) action = "prior_family_or_held_out";
            else if (dev && line == 1) action = "reviewed_no_correct_option";
            else if (accepted == maxAccepted) action = "source_cap";
            else if (!TryOptions(item, out var candidates, out var target)) action = "ambiguous_options_or_key";
            else
            {
                var id = $"aqua-{split}-{line}";
                var row = new TrainingRow(id, family, id, split, "en", MarkerQuestionType.Choice,
                    question, "Choose the correct answer to the math problem.", candidates, target, hash, line)
                {
                    Source = new(Dataset, Revision, "aqua/" + asset.Name, asset.Sha256, dev ? "dev" : "train", line)
                };
                Corpus.Validate(row);
                rows.Add(row);
                accepted++;
                action = "accepted_crowd_reference";
            }
            ledger.WriteLine($"{asset.Name}\t{line}\t{hash}\t{family}\t{action}");
            if (line % 10000 == 0) Console.WriteLine($"AQuA {split} scanned={line}/{maxRows} accepted={accepted}");
        }
        if (reader.ReadLine() is not null || (!dev && physical != maxRows) || accepted == 0)
            throw new InvalidDataException("AQuA record bound or split counts differ.");
        Console.WriteLine($"AQuA {split} physical={physical} accepted={accepted} excluded={physical - accepted}");
    }

    private static bool TryOptions(AlgebraItem item, out TrainingCandidate[] candidates, out float[] target)
    {
        candidates = new TrainingCandidate[5];
        target = new float[5];
        if (item.Correct is not { Length: 1 } || item.Correct[0] is < 'A' or > 'E' ||
            item.Options is not { Length: 5 }) return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < 5; index++)
        {
            var option = item.Options[index]?.Trim();
            if (option is not { Length: >= 3 } || option[0] != 'A' + index || option[1] != ')') return false;
            var value = option[2..].Trim();
            if (value.Length == 0 || !seen.Add(value)) return false;
            candidates[index] = new(option[..1], value);
        }
        target[item.Correct[0] - 'A'] = 1;
        return true;
    }
}

internal sealed record AlgebraItem(
    [property: JsonPropertyName("question")] string? Question,
    [property: JsonPropertyName("options")] string?[]? Options,
    [property: JsonPropertyName("correct")] string? Correct);

[JsonSerializable(typeof(AlgebraItem))]
internal partial class AlgebraJson : JsonSerializerContext { }
