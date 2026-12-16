using Sezika;

namespace Sezika.RepositoryTrainer;

internal static class BiasSchedule
{
    private const string Civil = "google/civil_comments";
    private const string Emotions = "google-research-datasets/go_emotions";
    private enum Pool { Yes, No, Civil, Emotions, Massive, Snli, Score }
    private static readonly int[] Counts = [5330, 3184, 2048, 2048, 2048, 2048, 1024];
    private const int Full = 2216, Warm = 256, Short = 352, Four = Full - Short;

    private static Pool Source(TrainingRow row) => (row.Split, row.Source?.Dataset, row.Type) switch
    {
        ("train", BiasRows.BoolQ, MarkerQuestionType.Boolean) when row.Target is [0f, 1f] => Pool.Yes,
        ("train", BiasRows.BoolQ, MarkerQuestionType.Boolean) when row.Target is [1f, 0f] => Pool.No,
        ("train", Civil, MarkerQuestionType.Boolean) => Pool.Civil,
        ("train", Emotions, MarkerQuestionType.Boolean) => Pool.Emotions,
        ("train", "AmazonScience/massive", MarkerQuestionType.Choice) => Pool.Massive,
        ("train", "stanfordnlp/snli", MarkerQuestionType.Choice) => Pool.Snli,
        ("train", "nvidia/HelpSteer", MarkerQuestionType.Score) => Pool.Score,
        _ => throw new InvalidDataException("Unsupported v5 training row.")
    };

    private static float Ratio(string arm, double negative, double positive) => arm switch
    {
        "sqrt" when negative > 0 && positive > 0 => (float)Math.Sqrt(negative / positive),
        "unit" => 1,
        "two" => 2,
        "four" => 4,
        "legacy24" => 24,
        _ => throw new InvalidDataException("Unknown arm or missing class mass.")
    };

    private static (TrainingRow Row, float Weight) Prepare(TrainingRow row, Pool pool, float ratio, RunBudget budget)
    {
        budget.Check();
        if (row.Type == MarkerQuestionType.Choice)
            return (ChoicePermutation.Permute(row, 17, 0, budget), 1f);
        if (pool is not (Pool.Civil or Pool.Emotions) || ratio == 1f) return (row, 1f);
        // Preserve soft targets. With the external factor Z, the gradient is Z*p - (t0/r,t1).
        float negative = row.Target[0] / ratio, positive = row.Target[1], z = negative + positive;
        if (!float.IsFinite(z) || z is <= 0 or > 64) throw new InvalidDataException("Invalid weighted mass.");
        return (row with { Target = [negative / z, positive / z] }, z);
    }

    // Integer cumulative quotas guarantee exact consumption. 352 batches use 3 BoolQ
    // instead of 4. In those batches the extra slot is Score. Of the other 1864,
    // 672 swap one alternating comment/choice slot for Score. Each complete batch
    // still contains at least one example of each BoolQ class and both task families.
    private static IEnumerable<Pool> Order(RunBudget budget)
    {
        static bool Due(int n, int count, int total) =>
            ((n + 1) * count + total - 1) / total != (n * count + total - 1) / total;
        int four = 0, swaps = 0, comments = 0, choices = 0;
        Pool Comment() => (comments++ & 1) == 0 ? Pool.Civil : Pool.Emotions;
        Pool Choice() => (choices++ & 1) == 0 ? Pool.Massive : Pool.Snli;
        for (int i = 0; i < Full; i++)
        {
            budget.Check();
            bool three = i >= Warm && Due(i - Warm, Short, Full - Warm);
            bool swap = !three && Due(four, 672, Four);
            bool swapComment = swap && (swaps++ & 1) == 0;
            bool extraNo = !three && (i < Warm || Due(four - Warm, 711, Four - Warm));
            if (!three) four++;
            yield return Pool.Yes;
            yield return Choice();
            yield return Pool.No;
            yield return Comment();
            yield return Pool.Yes;
            yield return swap && !swapComment ? Pool.Score : Choice();
            yield return three ? Pool.Score : extraNo ? Pool.No : Pool.Yes;
            yield return swapComment ? Pool.Score : Comment();
            if ((i + 1) % 512 == 0) Console.WriteLine($"bias schedule batches={i + 1}/{Full}");
        }
        yield return Pool.Yes;
        yield return Pool.No;
    }

    internal static (TrainingRow Row, float Weight)[] Build(TrainingRow[] rows, string arm, RunBudget budget)
    {
        budget.Check();
        if (rows.Length < BiasRows.Train || rows.Length > BiasRows.Maximum)
            throw new InvalidDataException("Expected bounded v5 rows.");
        var groups = new List<TrainingRow>[Counts.Length];
        var ratios = new float[Counts.Length];
        var indices = new int[Counts.Length];
        for (int i = 0; i < groups.Length; i++) { budget.Check(); groups[i] = new(Counts[i]); }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            budget.Check();
            if (row.Split == "development") continue;
            int i = (int)Source(row);
            if (groups[i].Count >= Counts[i] || !ids.Add(row.RecordId))
                throw new InvalidDataException("Repeated training row or source overflow.");
            groups[i].Add(row);
        }
        for (int i = 0; i < groups.Length; i++)
        {
            budget.Check();
            if (groups[i].Count != Counts[i]) throw new InvalidDataException("Training denominator differs.");
            groups[i] = groups[i].OrderBy(row =>
            {
                budget.Check();
                return Data.Hash("bias-v5/17/" + row.RecordId);
            }, StringComparer.Ordinal).ThenBy(row => row.RecordId, StringComparer.Ordinal).ToList();
            ratios[i] = 1;
            if ((Pool)i is Pool.Civil or Pool.Emotions)
            {
                double negative = 0, positive = 0;
                foreach (var row in groups[i])
                {
                    budget.Check();
                    negative += row.Target[0];
                    positive += row.Target[1];
                }
                ratios[i] = Ratio(arm, negative, positive);
                Console.WriteLine(FormattableString.Invariant($"arm={arm} source={(Pool)i} negativeMass={negative:R} positiveMass={positive:R} ratio={ratios[i]:R}"));
            }
        }
        var result = new (TrainingRow Row, float Weight)[BiasRows.Train];
        int position = 0;
        foreach (Pool pool in Order(budget))
        {
            budget.Check();
            int i = (int)pool;
            result[position++] = Prepare(groups[i][indices[i]++], pool, ratios[i], budget);
        }
        if (position != result.Length || !indices.SequenceEqual(Counts))
            throw new InvalidDataException("Unconsumed v5 training rows.");
        return result;
    }

    internal static void Check(RunBudget budget)
    {
        budget.Check();
        var tiny = Order(budget).Take(8).ToArray();
        if (!tiny.SequenceEqual(new[] { Pool.Yes, Pool.Massive, Pool.No, Pool.Civil,
                Pool.Yes, Pool.Snli, Pool.No, Pool.Score }))
            throw new InvalidDataException("Unexpected first batch.");
        var soft = new TrainingRow("tiny", Data.Hash("family"), "1", "train", "en",
            MarkerQuestionType.Boolean, "state", "question", [new("false","false"), new("true","true")],
            [0.75f, 0.25f], Data.Hash("line"), 1);
        foreach (var (arm, expected) in new[] { ("sqrt", 3f), ("unit", 1f), ("two", 2f), ("four", 4f), ("legacy24", 24f) })
        {
            budget.Check();
            float ratio = Ratio(arm, 9, 1);
            var (row, z) = Prepare(soft, Pool.Civil, ratio, budget);
            if (ratio != expected || MathF.Abs(row.Target[0] * z - 0.75f / expected) > 1e-6f ||
                MathF.Abs(row.Target[1] * z - 0.25f) > 1e-6f || soft.Target[0] != 0.75f)
                throw new InvalidDataException("Weighted gradient identity differs.");
        }
        int batches = 0;
        var counts = new int[Counts.Length];
        foreach (var batch in Order(budget).Chunk(8))
        {
            budget.Check();
            if (++batches > Full + 1 || batch.Length != (batches <= Full ? 8 : 2) ||
                !batch.Contains(Pool.Yes) || !batch.Contains(Pool.No) ||
                (batches <= Warm && (batch.Count(p => p == Pool.Yes) != 2 || batch.Count(p => p == Pool.No) != 2)) ||
                (batches <= Full && (!batch.Any(p => p is Pool.Civil or Pool.Emotions) ||
                    !batch.Any(p => p is Pool.Massive or Pool.Snli))))
                throw new InvalidDataException("Batch isolation or quota differs.");
            foreach (var pool in batch) counts[(int)pool]++;
        }
        if (batches != Full + 1 || !counts.SequenceEqual(Counts)) throw new InvalidDataException("v5 totals differ.");
        Console.WriteLine("PASS v5 source quotas, paired BoolQ, 2216 full batches + 2 records, five soft weighting arms.");
    }
}
