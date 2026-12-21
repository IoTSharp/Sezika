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
        // BoolQ hard labels use BooleanClassWeight below. This arm keeps the
        // existing soft-label source weighting unchanged.
        "bool-balanced" => 1,
        "position-control" => 1,
        _ => throw new InvalidDataException("Unknown arm or missing class mass.")
    };

    // Equalize the total BoolQ loss mass while keeping the number of records
    // and the combined BoolQ mass fixed. The constants are the pinned v5
    // training denominator, not a value fitted on development labels.
    internal static float BooleanClassWeight(TrainingRow row)
    {
        if (row.Source?.Dataset != BiasRows.BoolQ || row.Type != MarkerQuestionType.Boolean ||
            row.Target is not ([0f, 1f] or [1f, 0f]))
            throw new InvalidDataException("Expected a hard-label BoolQ training row.");
        const float positives = 5330f;
        const float negatives = 3184f;
        return row.Target[1] == 1f
            ? (positives + negatives) / (2f * positives)
            : (positives + negatives) / (2f * negatives);
    }

    private static (TrainingRow Row, float Weight) Prepare(TrainingRow row, Pool pool, float ratio, RunBudget budget, int seed)
    {
        budget.Check();
        if (row.Type == MarkerQuestionType.Choice)
            return (ChoicePermutation.Permute(row, seed, 0, budget), 1f);
        if ((pool is Pool.Yes or Pool.No) && ratio != 1f)
            return (row, ratio);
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
    private static IEnumerable<Pool> Order(RunBudget budget, bool positionControl = false, int seed = 17)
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
            Pool[] batch =
            [
                Pool.Yes,
                Choice(),
                Pool.No,
                Comment(),
                Pool.Yes,
                swap && !swapComment ? Pool.Score : Choice(),
                three ? Pool.Score : extraNo ? Pool.No : Pool.Yes,
                swapComment ? Pool.Score : Comment()
            ];
            // The control arm only swaps one positive and one negative BoolQ
            // slot. All other source slots and per-batch quotas stay fixed.
            if (positionControl && ((i + seed) & 1) == 0)
                (batch[0], batch[2]) = (batch[2], batch[0]);
            foreach (var pool in batch) yield return pool;
            if ((i + 1) % 512 == 0) Console.WriteLine($"bias schedule batches={i + 1}/{Full}");
        }
        if (positionControl && ((Full + seed) & 1) == 0)
        {
            yield return Pool.No;
            yield return Pool.Yes;
        }
        else
        {
            yield return Pool.Yes;
            yield return Pool.No;
        }
    }

    private static string Prefix(int seed) => seed switch
    {
        17 => "bias-v5/17/",
        29 => "bias-v5/29/",
        41 => "bias-v5/41/",
        _ => throw new ArgumentOutOfRangeException(nameof(seed), "Expected seed 17, 29 or 41.")
    };

    // Labels are semantic IDs, not the candidate positions in the source row.
    private static int SnliLabel(TrainingRow row)
    {
        if (Source(row) != Pool.Snli || row.Candidates.Length != 3 ||
            row.Candidates.Any(c => c.Id is not ("0" or "1" or "2")) ||
            row.Candidates.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != 3)
            throw new InvalidDataException("Expected the three distinct SNLI training labels.");
        int target = row.Target switch
        {
            [1f, 0f, 0f] => 0,
            [0f, 1f, 0f] => 1,
            [0f, 0f, 1f] => 2,
            _ => throw new InvalidDataException("Expected a one-hot SNLI training label.")
        };
        return row.Candidates[target].Id[0] - '0';
    }

    // Preserve the seeded order within each label. Exhausted queues are skipped, never refilled.
    private static List<TrainingRow> InterleaveSnli(List<TrainingRow> sorted, int seed, RunBudget budget)
    {
        budget.Check();
        if (sorted.Count < 1 || sorted.Count > Counts[(int)Pool.Snli])
            throw new InvalidDataException("Unexpected SNLI training pool size.");
        Queue<TrainingRow>[] queues = [new(), new(), new()];
        foreach (var row in sorted)
        {
            budget.Check();
            queues[SnliLabel(row)].Enqueue(row);
        }
        var result = new List<TrainingRow>(sorted.Count);
        int current = seed % 3;
        for (int i = 0; i < sorted.Count; i++)
        {
            budget.Check();
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var queue = queues[current];
                current = (current + 1) % 3;
                if (!queue.TryDequeue(out var row)) continue;
                result.Add(row);
                break;
            }
            if (result.Count != i + 1) throw new InvalidDataException("Missing SNLI training row.");
            if ((i + 1) % 512 == 0) Console.WriteLine($"SNLI interleaved={i + 1}/{sorted.Count}");
        }
        return result;
    }

    internal static (TrainingRow Row, float Weight)[] Build(TrainingRow[] rows, string arm, RunBudget budget,
        int seed = 17, bool balanced = false)
    {
        budget.Check();
        string prefix = Prefix(seed);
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
                return Data.Hash(prefix + row.RecordId);
            }, StringComparer.Ordinal).ThenBy(row => row.RecordId, StringComparer.Ordinal).ToList();
            if (balanced && (Pool)i == Pool.Snli) groups[i] = InterleaveSnli(groups[i], seed, budget);
            ratios[i] = 1;
            if (arm == "bool-balanced" && ((Pool)i is Pool.Yes or Pool.No))
                ratios[i] = BooleanClassWeight(groups[i][0]);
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
        foreach (Pool pool in Order(budget, arm == "position-control", seed))
        {
            budget.Check();
            int i = (int)pool;
            result[position++] = Prepare(groups[i][indices[i]++], pool, ratios[i], budget, seed);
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
        var control = Order(budget, true, 16).Take(8).ToArray();
        if (control.SequenceEqual(tiny) || control[0] != Pool.No || control[2] != Pool.Yes)
            throw new InvalidDataException("Position control did not swap BoolQ slots.");
        var soft = new TrainingRow("tiny", Data.Hash("family"), "1", "train", "en",
            MarkerQuestionType.Boolean, "state", "question", [new("false","false"), new("true","true")],
            [0.75f, 0.25f], Data.Hash("line"), 1);
        foreach (var (arm, expected) in new[] { ("sqrt", 3f), ("unit", 1f), ("two", 2f), ("four", 4f), ("legacy24", 24f) })
        {
            budget.Check();
            float ratio = Ratio(arm, 9, 1);
            var (row, z) = Prepare(soft, Pool.Civil, ratio, budget, 17);
            if (ratio != expected || MathF.Abs(row.Target[0] * z - 0.75f / expected) > 1e-6f ||
                MathF.Abs(row.Target[1] * z - 0.25f) > 1e-6f || soft.Target[0] != 0.75f)
                throw new InvalidDataException("Weighted gradient identity differs.");
        }
        var yes = soft with { Source = new(BiasRows.BoolQ, "fixture", "fixture", Data.Hash("file"), "train", 1), Target = [0f, 1f] };
        var no = yes with { RecordId = "no", Target = [1f, 0f] };
        float yesWeight = BooleanClassWeight(yes), noWeight = BooleanClassWeight(no);
        if (MathF.Abs(yesWeight * Counts[0] + noWeight * Counts[1] - (Counts[0] + Counts[1])) > 1e-3f ||
            MathF.Abs(yesWeight * Counts[0] - noWeight * Counts[1]) > 1e-3f ||
            MathF.Abs(yesWeight - 0.7986867f) > 1e-5f || MathF.Abs(noWeight - 1.3369975f) > 1e-5f)
            throw new InvalidDataException("Boolean inverse-frequency mass differs.");
        if (Prepare(yes, Pool.Yes, yesWeight, budget, 17).Weight != yesWeight ||
            Prepare(no, Pool.No, noWeight, budget, 17).Weight != noWeight)
            throw new InvalidDataException("Boolean class weight was not attached to the training row.");
        var example = soft with
        {
            Type = MarkerQuestionType.Choice,
            Candidates = [new("1", "Neutral"), new("2", "Contradicted"), new("0", "Entailed")],
            Target = [0, 0, 1],
            Source = new("stanfordnlp/snli", "fixture", "fixture", Data.Hash("file"), "train", 1)
        };
        var second = example with { RecordId = "b" };
        var third = example with { RecordId = "c", Target = [1, 0, 0] };
        var fourth = example with { RecordId = "d", Target = [0, 1, 0] };
        var fifth = example with { RecordId = "e" };
        foreach (int seed in new[] { 17, 29 })
        {
            budget.Check();
            if (!InterleaveSnli([third], seed, budget).SequenceEqual([third]))
                throw new InvalidDataException("SNLI singleton was lost.");
            var order = InterleaveSnli([example, second, third, fourth, fifth], seed, budget);
            if (!order.SequenceEqual([fourth, example, third, second, fifth]))
                throw new InvalidDataException("SNLI class rotation or exhaustion differs.");
            var (prepared, weight) = Prepare(example, Pool.Snli, 1, budget, seed);
            if (weight != 1 || SnliLabel(prepared) != 0 ||
                !prepared.Candidates.SequenceEqual(ChoicePermutation.Permute(example, seed, 0, budget).Candidates))
                throw new InvalidDataException("Choice seed or truth changed.");
        }
        try
        {
            _ = SnliLabel(example with { Target = [0.5f, 0, 0.5f] });
            throw new InvalidOperationException("Soft SNLI target accepted.");
        }
        catch (InvalidDataException) { }
        try
        {
            _ = Prefix(18);
            throw new InvalidOperationException("Unsupported seed accepted.");
        }
        catch (ArgumentOutOfRangeException) { }
        Console.WriteLine("PASS v5 seeds 17/29, SNLI label rotation, exhaustion and hard targets.");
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
        Console.WriteLine("PASS v5 source quotas, paired BoolQ, position control, five soft weighting arms and BoolQ inverse-frequency weights.");
    }
}
