using System.Text.Json;

namespace Sezika.RepositoryTrainer;

internal static partial class MultilingualSource
{
    private const string PriorRowsSha = "9db79b339c19f2f1ad7261a61250e64c5dbb97a9279536e0d2c83395f20b9e70";
    private static readonly Locale[] UnseenLocales =
    [
        new("ja-JP", "c22df382db6aa4a23dd1e7f62a2ac8f01c6158865771ad25201696be7201ab79"),
        new("de-DE", "5e09cc550b38d37faf002e0ff42103acd330906e23032689e8f071e1cf3ff621")
    ];

    // MASSIVE's multilingual family is a deterministic function of the source id.
    // The original development observations are excluded alongside all training rows.
    private sealed class PriorSelection
    {
        internal readonly HashSet<string> Ids = new(StringComparer.Ordinal);
        internal readonly HashSet<string> States = new(StringComparer.Ordinal);

        internal string? Exclusion(Example example, HashSet<string> selectedIds) =>
            example.Split == "test" ? "reserved_test" :
            example.Split != "dev" ? "reserved_train" :
            Ids.Contains(example.Id) ? "prior_family" :
            States.Contains(example.Key) ? "prior_state" :
            selectedIds.Contains(example.Id) ? "duplicate_family" : null;
    }

    internal static void CheckUnseen(RunBudget budget)
    {
        budget.Check();
        var prior = new PriorSelection();
        prior.Ids.Add("5");
        prior.States.Add(StateKey("Any news?"));
        var ids = new HashSet<string>(StringComparer.Ordinal) { "4" };
        var locale = UnseenLocales[0];
        var dev = Parse("""{"locale":"ja-JP","id":"7","partition":"dev","intent":"news_query","utt":"ニュース"}""", locale, 1, true);
        var train = Parse("""{"locale":"ja-JP","id":"2","partition":"train"}""", locale, 2, true);
        var test = Parse("""{"locale":"ja-JP","id":"1","partition":"test"}""", locale, 3, true);
        if (prior.Exclusion(dev, ids) != null || dev.Key.Length == 0 ||
            prior.Exclusion(train, ids) != "reserved_train" || prior.Exclusion(test, ids) != "reserved_test" ||
            prior.Exclusion(dev with { Id = "5" }, ids) != "prior_family" ||
            prior.Exclusion(dev with { Id = "4" }, ids) != "duplicate_family" ||
            prior.Exclusion(dev with { Key = StateKey("any NEWS!") }, ids) != "prior_state")
            throw new InvalidDataException("MASSIVE additional-language exclusions failed.");
        Console.WriteLine("MASSIVE unseen development selection checks passed.");
    }

    internal static async Task<TrainingRow[]> CollectUnseenAsync(string freshRoot, RunBudget budget, string archive)
    {
        CheckUnseen(budget);
        var priorPath = Data.Within(archive, "rows.jsonl");
        var original = Data.Within(archive, "massive");
        var path = Data.Within(original, Package);
        var guide = Data.Within(original, "README.md");
        using var priorLease = File.OpenRead(priorPath);
        using var packageLease = File.OpenRead(path);
        if (priorLease.Length != 2068760 || Data.FileHash(priorPath, budget) != PriorRowsSha ||
            packageLease.Length != 40251390 || Data.FileHash(path, budget) != PackageHash ||
            new FileInfo(guide).Length != 20710 || Data.FileHash(guide, budget) != GuideSha)
            throw new InvalidDataException("MASSIVE 1.1 original archive, documentation or prior selection changed.");

        var prior = new PriorSelection();
        using var input = new StreamReader(priorLease, Strict, false);
        for (int index = 0; index < 1728; index++)
        {
            budget.Check();
            var line = input.ReadLine() ?? throw new InvalidDataException("Short prior MASSIVE selection.");
            var row = JsonSerializer.Deserialize(line, TrainerJson.Default.TrainingRow) ?? throw new InvalidDataException();
            Corpus.Validate(row);
            if (row.Source?.Dataset != Dataset || row.Source.Revision != Release ||
                row.Language is not ("en" or "zh" or "es") ||
                row.Family != Data.Hash(Dataset + "/" + Release + "/" + row.OriginalStateId) ||
                !prior.States.Add(StateKey(row.State)))
                throw new InvalidDataException("Unexpected prior MASSIVE identity or duplicate state.");
            prior.Ids.Add(row.OriginalStateId);
            if ((index + 1) % 432 == 0) Console.WriteLine($"MASSIVE exclusions {index + 1}/1728");
        }
        if (input.ReadLine() != null || prior.Ids.Count != 1560 || prior.States.Count != 1728)
            throw new InvalidDataException("MASSIVE prior families or states differ.");

        var root = Data.Within(freshRoot, "massive");
        if (Directory.Exists(root)) throw new IOException("Fresh MASSIVE output required.");
        Directory.CreateDirectory(root);
        using var assets = new StreamWriter(new FileStream(Data.Within(root, "assets.tsv"), FileMode.CreateNew), Strict);
        assets.WriteLine("uri\tbytes\tsha256");
        assets.WriteLine($"{Guide}\t20710\t{GuideSha}");
        assets.WriteLine($"{PackageUrl}\t{packageLease.Length}\t{PackageHash}");
        assets.WriteLine($"prior/rows.jsonl\t{priorLease.Length}\t{PriorRowsSha}");
        await Extract(path, root, assets, budget, UnseenLocales);
        var examples = ReadExamples(root, UnseenLocales, budget, devOnly: true);
        return Select(root, examples, budget, UnseenLocales, prior);
    }
}
