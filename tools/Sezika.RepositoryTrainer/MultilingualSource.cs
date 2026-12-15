using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Sezika.RepositoryTrainer;

// MASSIVE translations share a source id. A family stays in one partition
// across locales, while each locale supplies one localized observation.
internal static partial class MultilingualSource
{
    private const string Dataset = "AmazonScience/massive";
    private const string Release = "1.1";
    private const string Package = "amazon-massive-dataset-1.1.tar.gz";
    private const string PackageUrl = "https://amazon-massive-nlu-dataset.s3.amazonaws.com/" + Package;
    private const string PackageHash = "4cba5faa11c71437928e17cb1b9b3d8b8e727e7ea363a3a9a8045e19c0491577";
    private const string Guide = "https://raw.githubusercontent.com/alexa/massive/f966f21846043aabef9b0f974fa7970027f43738/README.md";
    private const string GuideSha = "431e25247129a2ae3dc50ffe4dbb2ed01e30b632b9326511795ebee32cbb068b";
    private static readonly UTF8Encoding Strict = new(false, true);
    private sealed record Locale(string Code, string Sha)
    {
        internal string FileName => $"1.1/data/{Code}.jsonl";
        internal string Language => Code[..2];
    }
    private static readonly Locale[] Locales =
    [
        new("en-US", "c70f75c6a543a26e249ec383df67733ad9b1066f6c0406c2e04a3f03356e407e"),
        new("es-ES", "310462a79fa181ff83c643a8d356c7b8155fd37a25e80a77ba3ca9b29305c4a5"),
        new("zh-CN", "992bf0bef3d678f08c27e514739bc851163e8f40f530bfb4d5970a2c24408ace")
    ];
    private static readonly TrainingCandidate[] Options =
    [
        new("calendar_set", "Schedule an event or reminder"),
        new("calendar_query", "Check the calendar or reminders"),
        new("calendar_remove", "Cancel an event or reminder"),
        new("email_query", "Check or find email messages"),
        new("email_sendemail", "Send an email"),
        new("news_query", "Get news updates"),
        new("datetime_query", "Ask for the time or date"),
        new("play_radio", "Play a radio station"),
        new("reject", "None of the listed intents applies")
    ];

    private static readonly string[] TrainOther = ["cooking_recipe", "transport_query", "qa_factoid", "social_post"];
    private static readonly string[] DevOther = ["alarm_set", "play_podcasts", "qa_definition", "lists_query"];
    private sealed record Example(Locale Locale, int Row, string Hash, string Id, string Split, string Label,
        string Text, string Key, string Rank);

    internal static async Task<TrainingRow[]> CollectAsync(string freshRoot, RunBudget budget, string? archive)
    {
        budget.Check();
        var sample = Parse("""{"locale":"en-US","id":"1","partition":"dev","intent":"news_query","utt":"Any news?"}""", Locales[0], 1);
        if (sample.Key != "ANYNEWS" || sample.Split != "dev" || TrainOther.Intersect(DevOther).Any() ||
            Options.Any(c => TrainOther.Contains(c.Id) || DevOther.Contains(c.Id)))
            throw new InvalidDataException("Invalid MASSIVE source design.");
        var root = Data.Within(freshRoot, "massive");
        if (Directory.Exists(root)) throw new IOException("Fresh MASSIVE archive required.");
        Directory.CreateDirectory(root);
        using var assets = new StreamWriter(new FileStream(Data.Within(root, "assets.tsv"), FileMode.CreateNew), Strict);
        assets.WriteLine("uri\tbytes\tsha256");
        await Acquire("README.md", Guide, 20710, GuideSha);
        var path = await Acquire(Package, PackageUrl, 40251390, PackageHash);
        await Extract(path, root, assets, budget, Locales);

        async Task<string> Acquire(string name, string url, int bytes, string sha)
        {
            var dest = Data.Within(root, name);
            if (archive != null)
            {
                var source = Data.Within(archive, name);
                if (new FileInfo(source).Length != bytes || Data.FileHash(source, budget) != sha)
                    throw new InvalidDataException($"MASSIVE frozen input changed: {name}.");
                Assets.CopyNew(source, dest, budget);
            }
            else
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    budget.Check();
                    Console.WriteLine($"MASSIVE {name} attempt={attempt + 1}/2");
                    using var client = new HttpClient(new HttpClientHandler
                    {
                        AllowAutoRedirect = false, UseCookies = false, UseProxy = attempt != 0,
                        Proxy = attempt == 0 ? null : new WebProxy("http://127.0.0.1:7890")
                    }) { MaxResponseContentBufferSize = bytes, Timeout = TimeSpan.FromSeconds(90) };
                    byte[] content;
                    try { content = await client.GetByteArrayAsync(url, budget.Token); }
                    catch (Exception e) when (attempt == 0 && !budget.Token.IsCancellationRequested &&
                        e is HttpRequestException or TaskCanceledException)
                    {
                        await Task.Delay(500, budget.Token);
                        continue;
                    }
                    if (content.Length != bytes || Data.Hash(content) != sha)
                        throw new InvalidDataException($"MASSIVE upstream changed: {name}.");
                    await using var output = new FileStream(dest, FileMode.CreateNew);
                    await output.WriteAsync(content, budget.Token);
                    break;
                }
            }
            if (Data.FileHash(dest, budget) != sha) throw new IOException("MASSIVE readback failed.");
            assets.WriteLine($"{url}\t{bytes}\t{sha}");
            return dest;
        }

        return Select(root, ReadExamples(root, Locales, budget), budget, Locales);
    }

    private static List<Example> ReadExamples(string root, Locale[] locales, RunBudget budget, bool devOnly = false)
    {
        var examples = new List<Example>(16521 * locales.Length);
        foreach (var locale in locales)
        {
            var pathIn = Data.Within(root, locale.FileName);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            using var input = new StreamReader(pathIn, Strict, false);
            for (int row = 1; row <= 20000; row++)
            {
                budget.Check();
                var line = input.ReadLine();
                if (line == null) break;
                var ex = Parse(line, locale, row, devOnly);
                if (!ids.Add(ex.Id)) throw new InvalidDataException("Duplicate MASSIVE id within locale.");
                examples.Add(ex);
                if (row % 5000 == 0) Console.WriteLine($"MASSIVE {locale.Code} rows={row}");
            }
            if (input.ReadLine() != null || ids.Count != 16521) throw new InvalidDataException($"MASSIVE {locale.Code} rows={ids.Count}.");
        }
        return examples;
    }

    private static async Task Extract(string path, string root, TextWriter assets, RunBudget budget, Locale[] locales)
    {
        var docs = new HashSet<string>(["1.1/CITATION.md", "1.1/NOTICE.md", "1.1/CHANGELOG.md", "1.1/LICENSE"], StringComparer.Ordinal);
        var wanted = new HashSet<string>(locales.Select(l => l.FileName).Concat(docs), StringComparer.Ordinal);
        using var gzip = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        long bytes = 0;
        for (int index = 0; index < 65; index++)
        {
            budget.Check();
            var entry = await tar.GetNextEntryAsync(false, budget.Token);
            if (entry == null)
            {
                if (wanted.Count != 0) throw new InvalidDataException("MASSIVE source members missing.");
                return;
            }
            if (entry.Length > 20_000_000 || (bytes += entry.Length) > 900_000_000)
                throw new InvalidDataException("MASSIVE archive bounds exceeded.");
            if (index % 10 == 0) Console.WriteLine($"MASSIVE members={index + 1}, bytes={bytes}");
            if (!wanted.Remove(entry.Name)) continue;
            if (entry.EntryType != TarEntryType.RegularFile || entry.DataStream == null)
                throw new InvalidDataException("Unexpected MASSIVE member type.");
            var file = Data.Within(root, entry.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var data = new byte[entry.Length];
            await entry.DataStream.ReadExactlyAsync(data, budget.Token);
            var hash = Data.Hash(data);
            if ((entry.Name == "1.1/LICENSE" && hash != "c2e6ea015269147de02117ebdd91f30ef09831251f5345fa8365273b1db1d435") ||
                (!docs.Contains(entry.Name) && hash != locales.Single(l => l.FileName == entry.Name).Sha))
                throw new InvalidDataException("MASSIVE source license or language changed.");
            await using (var output = new FileStream(file, FileMode.CreateNew))
                await output.WriteAsync(data, budget.Token);
            if (Data.FileHash(file, budget) != hash) throw new IOException("MASSIVE member readback failed.");
            assets.WriteLine($"{PackageUrl}#{entry.Name}\t{entry.Length}\t{hash}");
        }
        throw new InvalidDataException("MASSIVE archive member limit exceeded.");
    }

    private static string StateKey(string text) =>
        new(text.Normalize(NormalizationForm.FormKC).ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static Example Parse(string line, Locale locale, int row, bool devOnly = false)
    {
        if (line.Length is < 2 or > 65536) throw new InvalidDataException("MASSIVE row length.");
        using var obj = JsonDocument.Parse(line, new() { MaxDepth = 10 });
        string Field(string name) => obj.RootElement.GetProperty(name).GetString() ?? throw new InvalidDataException(name);
        var id = Field("id");
        var split = Field("partition");
        if (Field("locale") != locale.Code || split is not ("train" or "dev" or "test") ||
            id.Length is < 1 or > 8 || !id.All(char.IsAsciiDigit)) throw new InvalidDataException("Invalid MASSIVE identity.");
        // Do not consume test utterances or labels for selection, balancing, training or evaluation.
        if (split == "test" || (devOnly && split != "dev"))
            return new(locale, row, Data.Hash(line), id, split, "", "", "", "");
        var label = Field("intent");
        var text = Field("utt");
        if (text.Length > 4096 || label.Length is < 1 or > 80 || label.Any(c => c != '_' && !char.IsAsciiLetterOrDigit(c)))
            throw new InvalidDataException("Invalid MASSIVE utterance or intent.");
        var key = StateKey(text);
        return new(locale, row, Data.Hash(line), id, split, label, text, key, Data.Hash("massive-order-v1\n" + locale.Code + "\n" + id));
    }

    private static TrainingRow[] Select(string root, List<Example> examples, RunBudget budget,
        Locale[] locales, PriorSelection? prior = null)
    {
        foreach (var translated in examples.GroupBy(e => e.Id))
        {
            budget.Check();
            if (translated.Count() != locales.Length || translated.Select(e => (e.Split, e.Label)).Distinct().Count() != 1)
                throw new InvalidDataException("MASSIVE parallel identity mismatch.");
        }
        var conflicts = examples.Where(e => e.Split == "dev" || (prior == null && e.Split == "train")).GroupBy(e => e.Key, StringComparer.Ordinal)
            .Where(g => g.Select(e => (e.Split, e.Label)).Distinct().Skip(1).Any()).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenLocaleIds = new HashSet<string>(StringComparer.Ordinal);
        var seenStates = new HashSet<string>(StringComparer.Ordinal);
        var selected = new Dictionary<Example, TrainingRow>();
        string[] splits = prior == null ? ["train", "dev"] : ["dev"];
        foreach (var split in splits)
        foreach (var locale in locales)
        {
            budget.Check();
            var others = split == "train" ? TrainOther : DevOther;
            var pool = examples.Where(e => e.Locale == locale && e.Split == split).ToLookup(e => e.Label);
            foreach (var intent in Options.Where(c => c.Id != "reject").Select(c => c.Id).Concat(others))
            {
                var known = !others.Contains(intent);
                int taken = 0, quota = known ? (split == "train" ? 48 : 6) : (split == "train" ? 32 : 4);
                foreach (var e in pool[intent].OrderBy(e => e.Rank, StringComparer.Ordinal))
                {
                    budget.Check();
                    if (prior?.Exclusion(e, seenIds) != null ||
                        e.Key.Length == 0 || e.Text.Contains('\uFFFD') || conflicts.Contains(e.Key) ||
                        seenLocaleIds.Contains(e.Locale.Code + "\0" + e.Id) || !seenStates.Add(e.Key)) continue;
                    // Original translations can share a family within a split.
                    // Additional development locales use disjoint families.
                    seenLocaleIds.Add(e.Locale.Code + "\0" + e.Id);
                    seenIds.Add(e.Id);
                    var family = Data.Hash(Dataset + "/" + Release + "/" + e.Id);
                    var answer = known ? e.Label : "reject";
                    var order = Options.OrderBy(c => Data.Hash("massive-choice-v1\n" + family + "\n" + c.Id), StringComparer.Ordinal).ToArray();
                    var row = new TrainingRow(locale.Language + "-massive-" + e.Id, family, e.Id,
                        split == "train" ? "train" : "development", locale.Language, MarkerQuestionType.Choice, e.Text,
                        "Which intent matches the request? Choose none if the intent is missing.", order,
                        order.Select(c => c.Id == answer ? 1f : 0f).ToArray(), e.Hash, e.Row)
                    {
                        Source = new(Dataset, Release, locale.FileName, locale.Sha, split, e.Row)
                    };
                    Corpus.Validate(row);
                    selected.Add(e, row);
                    if (++taken == quota) break;
                }
                if (taken != quota) throw new InvalidDataException($"MASSIVE {locale.Code} {split} {intent} {taken}/{quota}.");
            }
            Console.WriteLine($"MASSIVE {locale.Code} {split} cumulative rows={selected.Count}");
        }
        using var ledger = new StreamWriter(new FileStream(Data.Within(root, "rows.tsv"), FileMode.CreateNew), Strict);
        ledger.WriteLine("locale\trow\tid\tsha256\tsplit\tintent\tdecision");
        int written = 0;
        foreach (var e in examples)
        {
            budget.Check();
            string decision = selected.TryGetValue(e, out var row) ? row.RecordId :
                prior?.Exclusion(e, seenIds) ?? (
                e.Split == "test" ? "reserved_test" : e.Key.Length == 0 || e.Text.Contains('\uFFFD') ? "invalid" :
                conflicts.Contains(e.Key) ? "conflict" : seenLocaleIds.Contains(e.Locale.Code + "\0" + e.Id) ? "selected_or_translation" :
                seenStates.Contains(e.Key) ? "duplicate" : "outside_task_or_quota");
            ledger.WriteLine($"{e.Locale.Code}\t{e.Row}\t{e.Id}\t{e.Hash}\t{e.Split}\t{e.Label}\t{decision}");
            if (++written % 10000 == 0) Console.WriteLine($"MASSIVE ledger {written}/{examples.Count}");
        }
        int expected = prior == null ? 1728 : 128;
        if (selected.Count != expected || seenLocaleIds.Count != expected || seenStates.Count != expected ||
            (prior != null && seenIds.Count != expected))
            throw new InvalidDataException("MASSIVE family, utterance or split denominator differs.");
        return selected.OrderBy(p => p.Key.Rank, StringComparer.Ordinal).Select(p => p.Value).ToArray();
    }
}
