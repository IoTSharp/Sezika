using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

// Rows are true semantic classes. Columns are Entailed, Neutral, Contradicted and a tied maximum.
internal sealed record LabelMatrix(int Rows, int[][] Votes, int[][] Consensus, int[] Truth);

internal static partial class CorpusWorkflow
{
    private sealed class LabelCounter(int limit, RunBudget budget)
    {
        private readonly int maximum = limit is >= 1 and <= 2048 ? limit :
            throw new ArgumentOutOfRangeException(nameof(limit));
        private readonly int[][] votes = [new int[4], new int[4], new int[4]];
        private readonly int[][] consensus = [new int[4], new int[4], new int[4]];
        private readonly int[] truth = new int[3];
        private readonly double[] logs = new double[3];
        private readonly HashSet<int> orders = [];
        private readonly HashSet<string> records = new(StringComparer.Ordinal);
        private TrainingRow? first;
        private string? split;
        private int label, rows;

        public void Observe(TrainingRow variant, FullEncoderPrediction result)
        {
            budget.Check();
            if (rows >= maximum || variant is not { Source.Dataset: SnliSource, Type: MarkerQuestionType.Choice,
                    Split: "train" or "development", Candidates.Length: 3, Target.Length: 3 } ||
                (split != null && variant.Split != split) || variant.Target.Any(x => x is not (0f or 1f)) ||
                variant.Target.Count(x => x == 1f) != 1 || !double.IsFinite(result.Loss) || result.Loss < 0)
                throw new InvalidDataException("Invalid SNLI matrix row, split, target or prediction.");
            Corpus.Validate(variant);
            var p = result.Probabilities;
            int winner = UniqueMaximum(p, 3);
            if (p.Any(x => x <= 0)) throw new InvalidDataException("Consensus requires positive probabilities.");
            int answer = SnliClass(variant.Candidates[Array.IndexOf(variant.Target, 1f)]);
            int code = 0;
            foreach (var candidate in variant.Candidates) code = code * 3 + SnliClass(candidate);
            if (first == null)
            {
                if (!records.Add(variant.RecordId)) throw new InvalidDataException("Duplicate matrix record.");
                split = variant.Split;
                first = variant;
                label = answer;
                Array.Clear(logs);
            }
            // The candidate and target arrays move with each permutation. All other fields must match.
            if (answer != label || (variant with { Candidates = first.Candidates, Target = first.Target }) != first ||
                !orders.Add(code))
                throw new InvalidDataException("Changed matrix example, semantic target or repeated order.");
            votes[label][winner < 0 ? 3 : SnliClass(variant.Candidates[winner])]++;
            double sum = p.Sum(x => (double)x);
            for (int j = 0; j < 3; j++)
                logs[SnliClass(variant.Candidates[j])] += Math.Log(p[j] / sum);
            if (orders.Count != 6) return;

            // Match Align's first-order summation and FP32 tie policy without relabeling development as train.
            var geo = first.Candidates.Select(c => Math.Exp(logs[SnliClass(c)] / 6)).ToArray();
            double z = geo.Sum();
            if (!double.IsFinite(z) || z <= 0 || z > 1 + 1e-12)
                throw new ArithmeticException("Invalid geometric mean normalization.");
            int best = UniqueMaximum(geo.Select(x => (float)(x / z)).ToArray(), 3);
            consensus[label][best < 0 ? 3 : SnliClass(first.Candidates[best])]++;
            truth[label]++;
            first = null;
            orders.Clear();
            rows++;
            if (rows == 1 || rows % 128 == 0 || rows == maximum)
                Console.WriteLine($"SNLI matrix rows={rows}, limit={maximum}");
        }

        public LabelMatrix Finish()
        {
            budget.Check();
            if (first != null || orders.Count != 0 || truth.Sum() != rows || records.Count != rows)
                throw new InvalidDataException("Missing matrix orders or inconsistent record count.");
            for (int i = 0; i < 3; i++)
                if (votes[i].Sum() != truth[i] * 6 || consensus[i].Sum() != truth[i])
                    throw new InvalidDataException("Incorrect SNLI matrix denominator.");
            return new(rows, votes.Select(v => v.ToArray()).ToArray(),
                consensus.Select(c => c.ToArray()).ToArray(), truth.ToArray());
        }
    }

    internal static void LabelMatrixChecks(RunBudget budget)
    {
        budget.Check();
        var row = new TrainingRow("tiny-matrix", Data.Hash("family"), "state-id", "train", "en",
            MarkerQuestionType.Choice, "state", "question",
            [new("2", "Contradicted"), new("0", "Entailed"), new("1", "Neutral")],
            [0f, 0f, 1f], Data.Hash("line"), 1)
        {
            Source = new(SnliSource, "tiny", "fixture", Data.Hash("file"), "train", 1)
        };
        var group = PositionBatch([(row, 1f)], budget).Select(x => x.Row).ToArray();
        var counter = new LabelCounter(2, budget);
        if (counter.Finish().Rows != 0 || group.Length != 6) throw new InvalidDataException("Matrix bounds.");
        // Five votes and the arithmetic mean favor Entailed. A near-zero sixth probability
        // puts Neutral first under the geometric mean. The initial order is [2,0,1].
        var samples = new float[6][];
        for (int i = 0; i < 6; i++)
        {
            budget.Check();
            float[] byId = i == 5 ? [.0001f, .9899f, .01f] : [.70f, .29f, .01f];
            samples[i] = group[i].Candidates.Select(c => byId[SnliClass(c)]).ToArray();
            counter.Observe(group[i], new(1, samples[i]));
        }
        var matrix = counter.Finish();
        var (_, _, mean) = ResolveOrders(samples, budget);
        if (mean != 1 || !Align(group, samples, budget).CorrectFirst || matrix.Rows != 1 ||
            !matrix.Truth.SequenceEqual([0, 1, 0]) || !matrix.Votes[1].SequenceEqual([5, 1, 0, 0]) ||
            !matrix.Consensus[1].SequenceEqual([0, 1, 0, 0]))
            throw new InvalidDataException("Unexpected ID mapping or geometric consensus.");

        // One FP32 increment on one order wins that vote, but disappears after averaging.
        var dev = new LabelCounter(1, budget);
        int calls = 0;
        _ = MeasureErrors([row with { Split = "development" }], variant =>
        {
            float first = calls == 0 ? .37500003f : .375f;
            float[] byId = [first, .375f, .25f];
            samples[calls++] = variant.Candidates.Select(c => byId[SnliClass(c)]).ToArray();
            return new(1, samples[calls - 1]);
        }, budget, dev.Observe);
        var ties = dev.Finish();
        if (UniqueMaximum(Align(group, samples, budget).Targets[0], 3) != -1 ||
            !ties.Votes[1].SequenceEqual([1, 0, 0, 5]) || !ties.Consensus[1].SequenceEqual([0, 0, 0, 1]))
            throw new InvalidDataException("Incorrect FP32 tie column.");

        void Reject(Action action)
        {
            budget.Check();
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Invalid label matrix accepted.");
        }
        var partialGroup = new LabelCounter(1, budget);
        partialGroup.Observe(group[0], new(1, samples[0]));
        Reject(() => partialGroup.Finish());
        Reject(() => partialGroup.Observe(group[0], new(1, samples[0])));
        Reject(() => partialGroup.Observe(group[1] with { Target = [1, 0, 0] }, new(1, samples[1])));
        Reject(() => counter.Observe(group[0] with { Split = "development" }, new(1, samples[0])));
        Reject(() => dev.Observe(row with { Split = "development", RecordId = "excess" }, new(1, samples[0])));
        Console.WriteLine("PASS SNLI votes, geometric consensus, FP32 ties, split isolation and incomplete groups.");
    }
}
