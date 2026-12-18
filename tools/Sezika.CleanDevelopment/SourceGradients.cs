using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record GradientAlignment(double MassiveL2, double SnliL2, double? Cosine, double Dot);

// Row counts include every expanded order. The step is the upcoming optimizer update.
internal sealed record SourceGradient(int Step, int MassiveRows, int MassiveTokens, int SnliRows, int SnliTokens,
    GradientAlignment Choice, GradientAlignment FinalNorm);

internal static partial class CorpusWorkflow
{
    private static GradientAlignment CompareGradients(float[] massive, float[] snli, RunBudget budget)
    {
        budget.Check();
        if (massive.Length is < 1 or > 2048 || massive.Length != snli.Length)
            throw new InvalidDataException("Expected two equal hidden-size gradient vectors.");
        double mm = 0, ss = 0, dot = 0;
        for (int i = 0; i < massive.Length; i++)
        {
            if (i % 256 == 0) budget.Check();
            double m = massive[i], s = snli[i];
            if (!double.IsFinite(m) || !double.IsFinite(s))
                throw new ArithmeticException("Non-finite source gradient.");
            mm += m * m;
            ss += s * s;
            dot += m * s;
        }
        double a = Math.Sqrt(mm), b = Math.Sqrt(ss);
        return new(a, b, a == 0 || b == 0 ? null : Math.Clamp(dot / (a * b), -1d, 1d), dot);
    }

    private static float SourceWeight(float weight, int subset, int expanded)
    {
        // The CUDA batch computes weight / subset. Preserve the original loss contribution
        // weight / expanded, including task weighting and the existing six-order scaling.
        if (expanded is < 1 or > 64 || subset < 1 || subset > expanded ||
            !float.IsFinite(weight) || weight > 64 || weight / expanded <= 0)
            throw new InvalidDataException("Invalid source gradient weight or denominator.");
        return (float)((double)weight * subset / expanded);
    }

    private static SourceGradient? ProbeSources(int step, (TrainingRow Row, float Weight)[] expanded,
        FullEncoderExample[] examples, float[] weights, CudaFullEncoderTrainer trainer, RunBudget budget)
    {
        budget.Check();
        if (expanded.Length is < 1 or > 64 || examples.Length != expanded.Length || weights.Length != expanded.Length)
            throw new InvalidDataException("Mismatched source gradient inputs.");
        var massive = new List<int>();
        var snli = new List<int>();
        for (int i = 0; i < expanded.Length; i++)
        {
            budget.Check();
            var row = expanded[i].Row;
            if (row is not { Split: "train", Source: not null })
                throw new InvalidDataException("Source gradients require training rows.");
            if (row.Source.Dataset is not ("AmazonScience/massive" or SnliSource)) continue;
            if (row.Type != MarkerQuestionType.Choice || examples[i].Type != row.Type ||
                examples[i].Markers.Length != row.Candidates.Length)
                throw new InvalidDataException("Expected a matching Choice input.");
            (row.Source.Dataset == SnliSource ? snli : massive).Add(i);
        }
        if (massive.Count == 0 || snli.Count == 0) return null;
        long completed = trainer.CompletedUpdates;
        var heads = trainer.CompletedHeadUpdates;
        if (step != completed + 1) throw new InvalidDataException("Wrong pre-update gradient step.");

        (int Tokens, float[] Choice, float[] Norm) Measure(List<int> indices)
        {
            budget.Check();
            var inputs = indices.Select(i => examples[i]).ToArray();
            var scales = indices.Select(i => SourceWeight(weights[i], indices.Count, expanded.Length)).ToArray();
            var result = trainer.BackwardWeightedBatch(inputs, scales, 120, budget.Token);
            try
            {
                budget.Check();
                if (result.CompletedUpdates != completed || !double.IsFinite(result.Loss) ||
                    result.TokenCount != inputs.Sum(x => x.Ids.Length))
                    throw new InvalidDataException("Source gradient result differs from its input batch.");
                var head = trainer.ReadParameter("head.linear.weight", gradient: true);
                var norm = trainer.ReadParameter("model.final_norm.weight", gradient: true);
                int hidden = trainer.Config.HiddenSize;
                if (head.Length != 3 * hidden || norm.Length != hidden)
                    throw new InvalidDataException("Unexpected source gradient tensor shape.");
                return (result.TokenCount, head.AsSpan((int)MarkerQuestionType.Choice * hidden, hidden).ToArray(), norm);
            }
            finally
            {
                // The next ComputeGradient clears all parameter gradients before accumulating.
                trainer.DiscardBatchGradient();
            }
        }

        var m = Measure(massive);
        var s = Measure(snli);
        if (trainer.CompletedUpdates != completed || trainer.CompletedHeadUpdates != heads)
            throw new InvalidDataException("Diagnostic gradient changed optimizer clocks.");
        return new(step, massive.Count, m.Tokens, snli.Count, s.Tokens,
            CompareGradients(m.Choice, s.Choice, budget), CompareGradients(m.Norm, s.Norm, budget));
    }

    internal static void SourceGradientChecks(RunBudget budget)
    {
        budget.Check();
        var opposite = CompareGradients([3, 4], [-6, -8], budget);
        var orthogonal = CompareGradients([3, 4], [-4, 3], budget);
        var zero = CompareGradients([0, 0], [1, 0], budget);
        if (opposite is not { MassiveL2: 5, SnliL2: 10, Cosine: -1, Dot: -50 } ||
            orthogonal is not { Cosine: 0, Dot: 0 } || zero is not { MassiveL2: 0, Cosine: null, Dot: 0 } ||
            CompareGradients([1], [0], budget).Cosine != null)
            throw new InvalidDataException("Invalid source gradient norms, cosine or dot product.");
        // One MASSIVE row, six SNLI orders, and one unrelated input in an eight-row batch.
        if (SourceWeight(2f, 1, 8) != .25f || Math.Abs(SourceWeight(2f / 6, 6, 8) - .25f) > 1e-7)
            throw new InvalidDataException("Source probe lost full-batch scaling.");
        try
        {
            CompareGradients([float.NaN], [1], budget);
            throw new InvalidDataException("Non-finite source gradient accepted.");
        }
        catch (ArithmeticException) { }
        Console.WriteLine("PASS source gradient norms, cosine, zero norm, invalid values and shared denominator.");
    }
}
