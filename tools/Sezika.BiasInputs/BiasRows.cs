using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sezika;

namespace Sezika.RepositoryTrainer;

internal sealed record BiasHeader(string Format, string PlanSha256, string AuditSha256, string OverlapSha256,
    string SourcePolicySha256, string DatasetCommit, int Train, int BoolQDevelopment,
    int BoolQDevelopmentPositive, int ChoiceDevelopment, bool ExperimentalOnly, bool FormalTrainingAdmitted);

[JsonSerializable(typeof(BiasHeader))]
internal partial class BiasJson : JsonSerializerContext;

// The parent v4 data, labels, order within a shard and train/development assignment
// are immutable. Only the training controller may shuffle the admitted training rows.
internal static class BiasRows
{
    internal const string Plan = "133912436370252c0abc1b79a93e289b94f31d4412d1be98afb26ccd753bc91f";
    internal const string Audit = "d283033f1557aae42523f491138cf31cd00828d1140d961a631aa8c880746ab8";
    internal const string Overlap = "8c1f5b5e05f40ba1447eb18248203b356fa2022f8e1001bf64f3101ee371e533";
    internal const string Policy = "57dfc53a758ad32d7ebcc0cb3b426a80e7da40e6f24be01d1bf7bb13b31655ed";
    internal const string Dataset = "5e180c4136f8dd72cb5f37cb8673bddcbe9bc7f5";
    internal const string BoolQ = "google/boolq";
    internal const int Train = 8514 + 4 * 2048 + 1024;
    internal const int Maximum = Train + 913 + 128;
    internal const int Limit = 256 * 1024 * 1024;
    internal readonly record struct Group(string Source, string Split, MarkerQuestionType Type, int Count);
    internal static readonly Group[] Groups =
    [
        new(BoolQ, "train", MarkerQuestionType.Boolean, 8514),
        new("google/civil_comments", "train", MarkerQuestionType.Boolean, 2048),
        new("google-research-datasets/go_emotions", "train", MarkerQuestionType.Boolean, 2048),
        new("AmazonScience/massive", "train", MarkerQuestionType.Choice, 2048),
        new("stanfordnlp/snli", "train", MarkerQuestionType.Choice, 2048),
        new("nvidia/HelpSteer", "train", MarkerQuestionType.Score, 1024),
        new("AmazonScience/massive", "development", MarkerQuestionType.Choice, 64),
        new("stanfordnlp/snli", "development", MarkerQuestionType.Choice, 64),
        new(BoolQ, "development", MarkerQuestionType.Boolean, 913)
    ];

    internal static string StateKey(string state) =>
        Data.Hash(state.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant());

    internal static BiasHeader Header(int count, int positives)
    {
        if (count is < 2 or > 913 || positives is < 1 or > 544 || count - positives is < 1 or > 369)
            throw new InvalidDataException("BoolQ development denominator or class totals invalid.");
        return new("private-bias-v5-ordered-prefix-v1", Plan, Audit, Overlap, Policy, Dataset, Train,
            count, positives, 128, true, false);
    }

    internal sealed class Isolation
    {
        readonly Dictionary<string, string> families = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> states = new(StringComparer.Ordinal);
        readonly HashSet<string> ids = new(StringComparer.Ordinal);

        internal void Admit(TrainingRow row, Group group)
        {
            Corpus.Validate(row);
            if (row.Source is not { } src || src.Dataset != group.Source || row.Split != group.Split ||
                row.Type != group.Type || src.Row != row.SourceRow || string.IsNullOrWhiteSpace(src.Path) ||
                string.IsNullOrWhiteSpace(src.Revision) || src.OriginalSplit is not ("train" or "unsplit") ||
                src.FileSha256.Length != 64 || !src.FileSha256.All(char.IsAsciiHexDigit) ||
                !row.SourceLineSha256.All(char.IsAsciiHexDigit) || !row.Family.All(char.IsAsciiHexDigit) ||
                (src.Dataset == BoolQ && row.Target is not ([0f, 1f] or [1f, 0f])) ||
                ids.Count >= Maximum || !ids.Add(row.RecordId))
                throw new InvalidDataException("Duplicate ID, source, type, label or split mismatch.");
            string key = StateKey(row.State);
            if ((families.TryGetValue(row.Family, out var familySplit) && familySplit != row.Split) ||
                (states.TryGetValue(key, out var stateSplit) && stateSplit != row.Split))
                throw new InvalidDataException("Family or normalized state crosses splits.");
            families[row.Family] = row.Split;
            states[key] = row.Split;
        }
    }

    internal static TrainingRow[] Load(string path, string sha, RunBudget budget)
    {
        path = Path.GetFullPath(path);
        _ = Data.Within(Path.GetDirectoryName(path)!, Path.GetFileName(path));
        if (new FileInfo(path).Length is < 1 or > Limit || Data.FileHash(path, budget) != sha)
            throw new InvalidDataException("Expected a bounded SHA-pinned v5 input package.");
        using var reader = new StreamReader(path, new UTF8Encoding(false, true), false);
        string Line(int bound)
        {
            budget.Check();
            string line = reader.ReadLine() ?? throw new InvalidDataException("Truncated v5 input.");
            if (line.Length > bound) throw new InvalidDataException("Oversized v5 input line.");
            return line;
        }
        var header = JsonSerializer.Deserialize(Line(4096), BiasJson.Default.BiasHeader) ??
            throw new InvalidDataException("Missing v5 header.");
        if (header != Header(header.BoolQDevelopment, header.BoolQDevelopmentPositive))
            throw new InvalidDataException("Private source scope or input identity differs.");
        var rows = new TrainingRow[Train + 128 + header.BoolQDevelopment];
        var isolation = new Isolation();
        int index = 0;
        foreach (var group in Groups)
        {
            int expected = group is { Source: BoolQ, Split: "development" } ? header.BoolQDevelopment : group.Count;
            int positives = 0;
            for (int i = 0; i < expected; i++)
            {
                var row = JsonSerializer.Deserialize(Line(4194304), TrainerJson.Default.TrainingRow) ??
                    throw new InvalidDataException("Null v5 row.");
                isolation.Admit(row, group);
                if (group.Source == BoolQ && row.Target[1] == 1f) positives++;
                rows[index++] = row;
                if (index % 4096 == 0) Console.WriteLine($"bias package checked={index}/{rows.Length}");
            }
            if (group.Source == BoolQ && positives != (group.Split == "train" ? 5330 : header.BoolQDevelopmentPositive))
                throw new InvalidDataException("BoolQ class totals differ.");
        }
        if (index != rows.Length || reader.ReadLine() != null || Data.FileHash(path, budget) != sha)
            throw new InvalidDataException("Extra rows or package changed while reading.");
        return rows;
    }

    internal static void Check(RunBudget budget)
    {
        void Reject(Action action)
        {
            budget.Check();
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Invalid bias input accepted.");
        }
        var row = new TrainingRow("a", Data.Hash("family"), "1", "train", "en",
            MarkerQuestionType.Boolean, "Test", "question", [new("false","false"), new("true","true")],
            [0, 1], Data.Hash("line"), 1) { Source = new(BoolQ, "rev", "path", Data.Hash("file"), "train", 1) };
        var test = new Isolation();
        test.Admit(row, Groups[0]);
        Reject(() => test.Admit(row, Groups[0]));
        Reject(() => test.Admit(row with { RecordId = "b", Split = "development", State = "other" }, Groups[^1]));
        Reject(() => test.Admit(row with { RecordId = "c", Split = "development", State = " ＴEST ", Family = Data.Hash("next") }, Groups[^1]));
        Reject(() => test.Admit(row with { RecordId = "d", Target = [0.5f, 0.5f] }, Groups[0]));
        Reject(() => test.Admit(row with { RecordId = "e", Split = "development" }, Groups[0]));
        Reject(() => test.Admit(row with { RecordId = "f", Candidates = [row.Candidates[1], row.Candidates[0]] }, Groups[0]));
        Reject(() => Header(913, 543));
        var header = Header(913, 544);
        if (JsonSerializer.Deserialize(JsonSerializer.Serialize(header, BiasJson.Default.BiasHeader),
            BiasJson.Default.BiasHeader) != header) throw new InvalidDataException("Header round trip failed.");
        Console.WriteLine("PASS bias split, state, family, duplicate, candidate and class checks.");
    }
}
