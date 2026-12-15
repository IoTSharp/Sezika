using System.Text.Json;
using Sezika;

namespace Sezika.RepositoryTrainer;

internal static partial class CorpusWorkflow
{
    internal const int MultiSteps = 384;
    private const string MultiSource = "AmazonScience/massive";

    // The draw is independent of the gold label. A hidden correct answer turns
    // into an explicit rejection. Removing a distractor must keep the target ID.
    private static TrainingRow Without(TrainingRow row, int omitted)
    {
        var choices = row.Candidates;
        if (omitted < 0 || omitted >= choices.Length || choices[omitted].Id == "reject" ||
            choices.Count(c => c.Id == "reject") != 1 || row.Target.Count(p => p == 1) != 1)
            throw new InvalidDataException("Invalid withheld option.");
        var answer = row.Target[omitted] == 1 ? "reject" : choices[Array.IndexOf(row.Target,1f)].Id;
        var kept = choices.Where((_, i) => i != omitted).ToArray();
        var result = row with { Candidates = kept, Target = kept.Select(c => c.Id == answer ? 1f : 0f).ToArray() };
        Corpus.Validate(result);
        return result;
    }

    private static TrainingRow[] MissingAnswers(TrainingRow[] dev, RunBudget budget)
    {
        var missing = new List<TrainingRow>();
        foreach (var row in dev)
        {
            budget.Check();
            if (row.Source!.Dataset != MultiSource) continue;
            var answer = Array.IndexOf(row.Target,1f);
            if (row.Candidates[answer].Id != "reject") missing.Add(Without(row,answer));
        }
        if (missing.Count != 144) throw new InvalidDataException("Expected 144 answerable development items.");
        return missing.ToArray();
    }

    private const string Hybrid17 = "decision-20261215-r7";
    private const string Hybrid43 = "decision-20261215-r8";

    // Decide whether to hide an option without inspecting its target. Use a
    // separate hash domain for the choice of distractor / correct answer.
    private static TrainingRow MaskChoice(TrainingRow row, int seed, bool hybrid, RunBudget budget)
    {
        budget.Check();
        if (row.Split != "train" || seed is not (17 or 43))
            throw new InvalidDataException("Expected training data and a fixed seed.");
        var key = seed.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + row.RecordId;
        if (hybrid && Data.Hash("mask-" + key)[0] >= '8') return row;
        var index = Enumerable.Range(0, row.Candidates.Length).Where(j => row.Candidates[j].Id != "reject")
            .MinBy(j => Data.Hash("omit-" + key + "/" + row.Candidates[j].Id), StringComparer.Ordinal);
        return Without(row, index);
    }

    internal static void CheckMask(RunBudget budget)
    {
        var row = new TrainingRow("en-massive-1", Data.Hash("family"), "1", "train", "en",
            MarkerQuestionType.Choice, "example", "pick",
            [new("a","A"),new("b","B"),new("reject","None")], [1,0,0], Data.Hash("source"), 1);
        var other = row with { Target = [0,1,0] };
        var x = MaskChoice(row, 17, false, budget);
        var y = MaskChoice(other, 17, false, budget);
        if (!x.Candidates.SequenceEqual(y.Candidates) || x.Candidates.Length != 2 ||
            x.Target[1] + y.Target[1] != 1 || x.Candidates[1].Id != "reject" ||
            !MaskChoice(row,43,true,budget).Candidates.SequenceEqual(MaskChoice(other,43,true,budget).Candidates))
            throw new InvalidDataException("Mask must be independent of the label.");
        Console.WriteLine("mask tiny passed");
    }

    private static (TrainingRow[] Train,TrainingRow[] Dev) MultilingualRows(string root, string sha,
        bool withhold, RunBudget budget, out int removed, int? hybridSeed = null)
    {
        var path = Data.Within(root,"rows.jsonl");
        if (sha != "9db79b339c19f2f1ad7261a61250e64c5dbb97a9279536e0d2c83395f20b9e70" ||
            Data.FileHash(path,budget) != sha) throw new InvalidDataException("Multilingual digest differs.");
        var families = new Dictionary<string,string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var splits = new Dictionary<string,string>(StringComparer.Ordinal);
        void Register(TrainingRow row)
        {
            budget.Check();
            var key = row.State.Normalize().Trim().ToUpperInvariant();
            if (!ids.Add(row.RecordId) ||
                (families.TryGetValue(row.Family, out var familySplit) && familySplit != row.Split) ||
                (splits.TryGetValue(key,out var split) && split != row.Split))
                throw new InvalidDataException("Cross-task duplicate family or split leak.");
            families[row.Family] = row.Split;
            splits[key] = row.Split;
        }
        var rows = new List<TrainingRow>();
        var descriptions = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path).Take(1729))
        {
            budget.Check();
            var row = JsonSerializer.Deserialize(line,TrainerJson.Default.TrainingRow) ?? throw new InvalidDataException();
            Corpus.Validate(row);
            if (row.Source?.Dataset != MultiSource || row.Source.Revision != "1.1" ||
                row.Family != Data.Hash(MultiSource + "/1.1/" + row.OriginalStateId) || row.Type != MarkerQuestionType.Choice ||
                row.Language is not ("zh" or "en" or "es") || !row.RecordId.StartsWith(row.Language+"-",StringComparison.Ordinal) ||
                (row.Split,row.Source.OriginalSplit) is not (("train","train") or ("development","dev")) ||
                row.Candidates.Length != 9 || row.Candidates.Count(c => c.Id=="reject") != 1 ||
                row.Target.Count(t=>t==1) != 1 || row.Target.Any(t=>t!=0 && t!=1))
                throw new InvalidDataException("Unexpected multilingual record.");
            foreach (var c in row.Candidates)
                if (!descriptions.TryAdd(c.Id,c.Text) && descriptions[c.Id]!=c.Text)
                    throw new InvalidDataException("Label semantics changed.");
            Register(row);
            rows.Add(row);
            if (rows.Count%512==0) Console.WriteLine($"multilingual scan {rows.Count}/1728");
        }
        if (rows.Count != 1728 || descriptions.Count != 9 || families.Count != 1560)
            throw new InvalidDataException("Unexpected language corpus size.");
        foreach (var split in new[]{"train","development"})
        foreach (var language in new[]{"en","zh","es"})
        {
            budget.Check();
            var subset = rows.Where(r=>r.Split==split && r.Language==language).ToArray();
            var n = split=="train" ? 512 : 64;
            if (subset.Length!=n || subset.Count(r=>r.Candidates[Array.IndexOf(r.Target,1f)].Id=="reject")!=n/4)
                throw new InvalidDataException("Unexpected open-set quota.");
        }
        var train = rows.Where(r=>r.Split=="train").OrderBy(r=>Data.Hash("mix-17/"+r.RecordId),StringComparer.Ordinal).ToArray();
        if (train.Length != OpenBatch*MultiSteps) throw new InvalidDataException("Multilingual train denominator differs.");
        var mix = new TrainingRow[OpenBatch*MultiSteps];
        removed = 0;
        for (int i=0;i<train.Length;i++)
        {
            budget.Check();
            var r = train[i];
            if (withhold || hybridSeed != null)
            {
                var original = r.Candidates[Array.IndexOf(r.Target,1f)].Id;
                r = MaskChoice(r, hybridSeed ?? 17, hybridSeed.HasValue, budget);
                if (original != r.Candidates[Array.IndexOf(r.Target,1f)].Id) removed++;
            }
            mix[i] = r;
        }
        var dev = rows.Where(r=>r.Split=="development").ToArray();
        return (mix,dev);
    }

    internal static void CheckMultilingual(string root,string sha,RunBudget budget)
    {
        var a = MultilingualRows(root,sha,false,budget,out int none);
        var b = MultilingualRows(root,sha,true,budget,out int removed);
        if (none != 0 || removed is <=0 or >=1152 || !a.Train.Select(r=>r.RecordId).SequenceEqual(b.Train.Select(r=>r.RecordId)) ||
            !a.Dev.Select(r=>r.RecordId).SequenceEqual(b.Dev.Select(r=>r.RecordId)))
            throw new InvalidDataException("Arm sample or withholding differs.");
        var missing = MissingAnswers(a.Dev,budget);
        if (missing.Any(r=>r.Candidates[Array.IndexOf(r.Target,1f)].Id!="reject"))
            throw new InvalidDataException("Missing answer must be rejected.");
        Console.WriteLine($"mix train={a.Train.Length} dev={a.Dev.Length} missing={missing.Length} withheldTargets={removed}");
        foreach (var seed in new[] { 17,43 })
        {
            budget.Check();
            var arm = MultilingualRows(root,sha,false,budget,out int targets,seed);
            int masked = arm.Train.Count(r=>r.Candidates.Length==8);
            if (masked is <=0 or >=1536 || targets<=0 || targets>=masked ||
                !arm.Dev.Select(r=>r.RecordId).SequenceEqual(a.Dev.Select(r=>r.RecordId)) ||
                arm.Dev.Any(r=>r.Candidates.Length!=9)) throw new InvalidDataException("Invalid hybrid mix.");
            for (int i=0;i<arm.Train.Length;i++)
            {
                budget.Check();
                var source=a.Train[i];
                var result=arm.Train[i];
                var truth=source.Candidates[Array.IndexOf(source.Target,1f)].Id;
                var expected=result.Candidates.Any(c=>c.Id==truth)?truth:"reject";
                if (source.RecordId!=result.RecordId || result.Candidates[Array.IndexOf(result.Target,1f)].Id!=expected ||
                    (seed==17 && result.Candidates.Length==8 && !result.Candidates.SequenceEqual(b.Train[i].Candidates)))
                    throw new InvalidDataException("Unexpected hybrid row or label.");
            }
            Console.WriteLine($"hybrid seed={seed} masked={masked} removedTargets={targets}");
        }
    }
}
