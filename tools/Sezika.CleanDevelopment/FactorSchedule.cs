using System.Text.Json;
using Sezika;

namespace Sezika.RepositoryTrainer;

internal static partial class CorpusWorkflow
{
    private const int FactorPrefixRows = 16 * 8;

    internal static void CheckFactorInputs(string input,RunBudget budget) =>
        VerifyFactors(BiasRows.Load(input,BiasPackage,budget),budget);

    private static (string Dataset, int Class) FactorPool(TrainingRow row) =>
        (row.Split, row.Source?.Dataset, row.Type) switch
        {
            ("train", BiasRows.BoolQ, MarkerQuestionType.Boolean) when row.Target is [1f, 0f] => (BiasRows.BoolQ, 0),
            ("train", BiasRows.BoolQ, MarkerQuestionType.Boolean) when row.Target is [0f, 1f] => (BiasRows.BoolQ, 1),
            ("train", string dataset, _) when dataset != BiasRows.BoolQ => (dataset, -1),
            _ => throw new InvalidDataException("Invalid factor pool or split.")
        };

    // Always start with the same seed-29 exposure, including the adjusted comment targets and weights.
    private static (TrainingRow Row, float Weight)[] FactorStream(TrainingRow[] rows, int orderSeed,
        int candidateSeed, RunBudget budget)
    {
        if (orderSeed is not (17 or 29) || candidateSeed is not (17 or 29))
            throw new ArgumentException("Expected order and candidate seeds 17 or 29.");
        var baseline = BiasSchedule.Build(rows, "sqrt", budget, 29);
        return ApplyFactors(rows, baseline, FactorPrefixRows, orderSeed, candidateSeed, budget);
    }

    private static (TrainingRow Row, float Weight)[] ApplyFactors(TrainingRow[] rows,
        (TrainingRow Row, float Weight)[] baseline, int count, int orderSeed, int candidateSeed, RunBudget budget)
    {
        budget.Check();
        if (count is < 1 or > FactorPrefixRows || baseline.Length < count || baseline.Length > BiasRows.Train ||
            rows.Length > BiasRows.Maximum) throw new InvalidDataException("Incorrect factor schedule size.");
        var original = new Dictionary<string, TrainingRow>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            budget.Check();
            if (row.Split == "train" && row.Type == MarkerQuestionType.Choice && !original.TryAdd(row.RecordId, row))
                throw new InvalidDataException("Duplicate original Choice record.");
        }

        var stream = baseline.ToArray();
        if (orderSeed == 17)
        {
            // Refill only this pool's existing slots. Sorting the entire source would replace the prefix sample.
            foreach (var pool in Enumerable.Range(0, count).GroupBy(i => FactorPool(baseline[i].Row)))
            {
                budget.Check();
                var sorted = pool.Select(i => baseline[i])
                    .OrderBy(x => Data.Hash("bias-v5/17/" + x.Row.RecordId), StringComparer.Ordinal)
                    .ThenBy(x => x.Row.RecordId, StringComparer.Ordinal).ToArray();
                int next = 0;
                foreach (int slot in pool)
                {
                    budget.Check();
                    stream[slot] = sorted[next++];
                }
            }
        }

        var prefix = baseline.Take(count).ToDictionary(x => x.Row.RecordId, StringComparer.Ordinal);
        for (int i = 0; i < stream.Length; i++)
        {
            budget.Check();
            var item = stream[i];
            if (i < count && (!prefix.Remove(item.Row.RecordId, out var expected) || expected != item ||
                FactorPool(item.Row) != FactorPool(baseline[i].Row)))
                throw new InvalidDataException("Prefix exposure, source slot or weight changed.");
            if (item.Row.Type == MarkerQuestionType.Choice)
            {
                if (!original.Remove(item.Row.RecordId, out var raw))
                    throw new InvalidDataException("Unknown or repeated factor Choice record.");
                var permuted = ChoicePermutation.Permute(raw, candidateSeed, 0, budget);
                if ((permuted with { Candidates = item.Row.Candidates, Target = item.Row.Target }) != item.Row)
                    throw new InvalidDataException("Choice metadata changed.");
                for (int j = 0; j < permuted.Candidates.Length; j++)
                {
                    int k = Array.IndexOf(raw.Candidates, permuted.Candidates[j]);
                    if (k < 0 || BitConverter.SingleToInt32Bits(permuted.Target[j]) != BitConverter.SingleToInt32Bits(raw.Target[k]))
                        throw new InvalidDataException("Choice candidate or label changed.");
                }
                stream[i] = (permuted, item.Weight);
            }
            if ((i + 1) % 4096 == 0) Console.WriteLine($"Factor schedule {i + 1}/{stream.Length}");
        }
        if (prefix.Count != 0 || original.Count != 0)
            throw new InvalidDataException("Missing training examples in factor schedule.");
        return stream;
    }

    internal static void FactorChecks(RunBudget budget)
    {
        budget.Check();
        var choice = new TrainingRow("choice", Data.Hash("family"), "1", "train", "en", MarkerQuestionType.Choice,
            "state", "question", [new("2", "Contradicted"), new("0", "Entailed"), new("1", "Neutral")],
            [0, 1, 0], Data.Hash("line"), 1) { Source = new(SnliSource, "rev", "file", Data.Hash("file"), "train", 1) };
        var single = ApplyFactors([choice], [(choice, 1f)], 1, 17, 17, budget);
        if (single[0].Row.Candidates[Array.IndexOf(single[0].Row.Target, 1f)].Id != "0")
            throw new InvalidDataException("Factor singleton lost its semantic label.");
        var yes = choice with
        {
            RecordId = "yes", Type = MarkerQuestionType.Boolean, Target = [0, 1],
            Candidates = [new("false", "false"), new("true", "true")],
            Source = choice.Source! with { Dataset = BiasRows.BoolQ }
        };
        var no = yes with { RecordId = "no", Target = [1, 0] };
        var other = yes with { RecordId = "other" };
        var suffix = choice with { RecordId = "suffix" };
        var rows = new[] { yes, no, other, choice, suffix };
        bool yesFirst = string.CompareOrdinal(Data.Hash("bias-v5/17/yes"), Data.Hash("bias-v5/17/other")) < 0;
        var a = yesFirst ? yes : other;
        var b = yesFirst ? other : yes;
        var rotated = ChoicePermutation.Permute(suffix, 29, 1, budget);
        (TrainingRow Row, float Weight)[] baseline = [(b, .75f), (no, 1f), (a, .25f), (choice, 1f), (rotated, 1f)];
        var changed = ApplyFactors(rows, baseline, 4, 17, 29, budget);
        if (changed[0] != (a, .25f) || changed[1] != baseline[1] || changed[2] != (b, .75f) ||
            !changed[4].Row.Candidates.SequenceEqual(ChoicePermutation.Permute(suffix, 29, 0, budget).Candidates) ||
            baseline[0].Row != b)
            throw new InvalidDataException("Factor prefix pools, weights or suffix differ.");
        Console.WriteLine("PASS factor singleton, source slots, BoolQ polarity, weights and suffix.");
    }

    internal static void VerifyFactors(TrainingRow[] rows, RunBudget budget)
    {
        var baseline = BiasSchedule.Build(rows, "sqrt", budget, 29);
        var orders = new Dictionary<int, string>();
        var candidates = new Dictionary<int, string>();
        static byte[] Bytes(TrainingRow row) => JsonSerializer.SerializeToUtf8Bytes(row, TrainerJson.Default.TrainingRow);
        foreach (var (order, candidate) in new[] { (29, 29), (29, 17), (17, 29), (17, 17) })
        {
            budget.Check();
            var stream = FactorStream(rows, order, candidate, budget);
            var last = new Dictionary<(string, int), (string Hash, string Id)>();
            for (int i = 0; i < stream.Length; i++)
            {
                budget.Check();
                var reference = baseline[i];
                var item = stream[i];
                if ((order == 29 || i >= FactorPrefixRows) && (item.Row.RecordId != reference.Row.RecordId ||
                    BitConverter.SingleToInt32Bits(item.Weight) != BitConverter.SingleToInt32Bits(reference.Weight)))
                    throw new InvalidDataException("Factor changed a fixed record or weight.");
                if (order == 29 && candidate == 29 && !Bytes(item.Row).AsSpan().SequenceEqual(Bytes(reference.Row)))
                    throw new InvalidDataException("Seed 29/29 differs from the original schedule.");
                if (i < FactorPrefixRows)
                {
                    var pool = FactorPool(item.Row);
                    string id = item.Row.RecordId;
                    string hash = Data.Hash((order == 17 ? "bias-v5/17/" : "bias-v5/29/") + id);
                    if (last.TryGetValue(pool, out var prior) && (string.CompareOrdinal(prior.Hash, hash) > 0 ||
                        (prior.Hash == hash && string.CompareOrdinal(prior.Id, id) >= 0)))
                        throw new InvalidDataException("Source prefix is not in seeded order.");
                    last[pool] = (hash, id);
                }
                if ((i + 1) % 4096 == 0) Console.WriteLine($"Factor verification {order}/{candidate} {i + 1}/{stream.Length}");
            }
            var prefix = stream.Take(FactorPrefixRows).Select(x => x.Row).ToArray();
            string orderSha = Data.Hash(string.Join("\n", prefix.Select(r => r.RecordId)));
            string candidateSha = Data.Hash(string.Join("\n", prefix.Where(r => r.Type == MarkerQuestionType.Choice)
                .OrderBy(r => r.RecordId, StringComparer.Ordinal).Select(r => Data.Hash(Bytes(r)))));
            if ((!orders.TryAdd(order, orderSha) && orders[order] != orderSha) ||
                (!candidates.TryAdd(candidate, candidateSha) && candidates[candidate] != candidateSha))
                throw new InvalidDataException("Changing one factor affected the other.");
            Console.WriteLine($"Factor prefix {order}/{candidate} rows={prefix.Length} order={orderSha} choices={candidateSha}");
        }
        if (orders[17] == orders[29] || candidates[17] == candidates[29])
            throw new InvalidDataException("A factor did not change the training prefix.");
        Console.WriteLine("PASS four factor schedules and byte-identical seed 29/29.");
    }
}
