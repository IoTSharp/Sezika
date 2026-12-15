using System.Globalization;
using Sezika;

namespace Sezika.RepositoryTrainer;

internal static class ChoicePermutation
{
    internal const string Algorithm = "choice-sha256-id-cyclic-v1";

    // Rank stable semantic IDs independently of the labels, candidate text and input positions.
    // Each complete cycle covers every (ID, position) pair exactly once, in n forwards.
    internal static TrainingRow Permute(TrainingRow row, int seed, int variant, RunBudget budget)
    {
        budget.Check();
        if (variant < 0) throw new ArgumentOutOfRangeException(nameof(variant));
        var order = Rank(row, seed);
        return Rotate(row, order, variant % order.Length, budget);
    }

    private static int[] Rank(TrainingRow row, int seed)
    {
        if (row.Type != MarkerQuestionType.Choice)
            throw new InvalidDataException("Only Choice candidates support permutation.");
        Corpus.Validate(row);
        var prefix = Algorithm + "\n" + seed.ToString(CultureInfo.InvariantCulture) + "\n" +
            row.RecordId.Length.ToString(CultureInfo.InvariantCulture) + ":" + row.RecordId + "\n";
        return Enumerable.Range(0, row.Candidates.Length)
            .OrderBy(i => Data.Hash(prefix + row.Candidates[i].Id), StringComparer.Ordinal)
            .ThenBy(i => row.Candidates[i].Id, StringComparer.Ordinal).ToArray();
    }

    private static TrainingRow Rotate(TrainingRow row, int[] order, int offset, RunBudget budget)
    {
        var candidates = new TrainingCandidate[order.Length];
        var target = new float[order.Length];
        for (var position = 0; position < order.Length; position++)
        {
            budget.Check();
            var original = order[(position + offset) % order.Length];
            candidates[position] = row.Candidates[original];
            target[position] = row.Target[original];
        }
        return row with { Candidates = candidates, Target = target };
    }

    // The predictor returns probabilities in the supplied order. Map each distribution
    // back before taking its mean. Preserve ties and count this as one evaluated row.
    internal static float[] Average(TrainingRow row, int seed, Func<TrainingRow, float[]> predict, RunBudget budget)
    {
        budget.Check();
        var order = Rank(row, seed);
        var n = order.Length;
        var sums = new double[n];
        for (var offset = 0; offset < n; offset++)
        {
            var permuted = Rotate(row, order, offset, budget);
            var probabilities = predict(permuted);
            budget.Check();
            if (probabilities.Length != n || probabilities.Any(p => !float.IsFinite(p) || p < 0 || p > 1) ||
                Math.Abs(probabilities.Sum(p => (double)p) - 1) > 2e-5)
                throw new InvalidDataException("Invalid Choice probability distribution.");
            for (var position = 0; position < n; position++)
            {
                var original = order[(position + offset) % n];
                if (permuted.Candidates[position].Id != row.Candidates[original].Id)
                    throw new InvalidDataException("Prediction changed the candidate order.");
                sums[original] += probabilities[position];
            }
        }
        return sums.Select(sum => (float)(sum / n)).ToArray();
    }

    internal static int Check(RunBudget budget)
    {
        var checks = 0;
        void Require(bool condition, string message)
        {
            budget.Check();
            if (!condition) throw new InvalidDataException(message);
            checks++;
        }
        foreach (var n in new[] { 2, 5, 7 })
        {
            budget.Check();
            var candidates = Enumerable.Range(0, n).Select(i => new TrainingCandidate($"id{i}", $"text{i}")).ToArray();
            var target = Enumerable.Range(1, n).Select(i => (float)(2.0 * i / (n * (n + 1)))).ToArray();
            var row = new TrainingRow("example", Data.Hash("family"), "state", "development", "en",
                MarkerQuestionType.Choice, "context", "pick", candidates.ToArray(), target.ToArray(), Data.Hash("source"), 1);
            var relabeled = row with { Target = target.Reverse().ToArray() };
            var reversed = relabeled with { Candidates = candidates.Reverse().ToArray() };
            var seen = new HashSet<(int Position, string Id)>();
            for (var offset = 0; offset < n; offset++)
            {
                budget.Check();
                var sample = Permute(row, 17, offset, budget);
                Corpus.Validate(sample);
                Require(sample.Candidates.SequenceEqual(Permute(row, 17, n + offset, budget).Candidates), "Cycle differs.");
                Require(sample.Candidates.SequenceEqual(Permute(relabeled, 17, offset, budget).Candidates), "Labels affected rank.");
                Require(sample.Candidates.SequenceEqual(Permute(reversed, 17, offset, budget).Candidates), "Input positions affected rank.");
                for (var position = 0; position < n; position++)
                {
                    var candidate = sample.Candidates[position];
                    var original = Array.FindIndex(candidates, c => c.Id == candidate.Id);
                    Require(original >= 0 && candidate == candidates[original] && sample.Target[position] == target[original] &&
                        seen.Add((position, candidate.Id)), "Candidate, target or position mismatch.");
                }
            }
            Require(seen.Count == n * n, "Incomplete positional coverage.");
            var firstOnly = new float[n];
            firstOnly[0] = 1;
            var flat = Average(row, 17, _ => firstOnly, budget);
            Require(flat.All(p => p == 1f / n), "Pure position bias survived aggregation.");
            var semantic = Average(row, 17, r => r.Candidates.Select(c => c.Id == "id1" ? 1f : 0f).ToArray(), budget);
            Require(semantic[1] == 1f && semantic.Sum() == 1f, "Semantic probability mapped to wrong candidate.");
            Require(row.Candidates.SequenceEqual(candidates) && row.Target.SequenceEqual(target), "Input modified.");
            Console.WriteLine($"choice permutation n={n},checks={checks},synthetic only");
        }
        return checks;
    }
}
