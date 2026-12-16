using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal static partial class CorpusWorkflow
{
    internal static void ConsistencyChecks(RunBudget budget, bool gpu)
    {
        budget.Check();
        var row = new TrainingRow("order-fixture", Data.Hash("family"), "state", "train", "en",
            MarkerQuestionType.Choice, "context", "question",
            [new("z","first"), new("a","second"), new("m","third")], [0,1,0], Data.Hash("line"), 1)
            { Source = new(SnliSource, "fixture", "fixture", Data.Hash("file"), "train", 1) };
        var variants = PositionBatch([(row,1f)], budget).Select(x => x.Row).ToArray();
        if (variants.Length != 6) throw new InvalidDataException("Incomplete fixture.");
        var ids = variants.Select(r => r.Candidates.Select(c =>
            Array.FindIndex(row.Candidates, original => original.Id == c.Id)).ToArray()).ToArray();

        // Independent scalar reference: the minimum mean reverse KL is the negative
        // log of the sum of the unnormalized geometric means, recomputed at every perturbation.
        double Objective(double[][] probabilities)
        {
            budget.Check();
            double ce = 0;
            double[] products = [1,1,1];
            for (int i = 0; i < 6; i++)
            {
                budget.Check();
                for (int j = 0; j < 3; j++)
                {
                    double p = probabilities[i][j];
                    products[ids[i][j]] *= p;
                    ce -= variants[i].Target[j] * Math.Log(p) / 6;
                }
            }
            return ce - Math.Log(products.Sum(x => Math.Pow(x, 1d / 6)));
        }
        static void Near(double value, double expected, double tolerance, string label)
        {
            if (!double.IsFinite(value) || !double.IsFinite(expected) || Math.Abs(value - expected) > tolerance)
                throw new InvalidDataException($"{label}: {value:R} vs {expected:R} (tolerance {tolerance:R}).");
        }
        static float[][] Single(double[][] p) => p.Select(v => v.Select(x => (float)x).ToArray()).ToArray();
        double[] same = [.25, .625, .125];
        var invariant = Single(ids.Select(v => v.Select(k => same[k]).ToArray()).ToArray());
        var exact = Align(variants, invariant, budget);
        Near(exact.Divergence, 0, 1e-7, "Aligned loss");
        Near(exact.Entropy, -same.Sum(p => p * Math.Log(p)), 1e-6, "Aligned entropy");
        for (int i = 0; i < 6; i++)
        {
            budget.Check();
            for (int j = 0; j < 3; j++)
                Near(exact.Targets[i][j], invariant[i][j], 1e-7, "Consensus mapped back to local position");
        }

        double[][] logits = [[1,-.3,.8],[-.7,1.3,.2],[.3,.7,-.8],[1.2,.1,-.9],[-.4,.5,1.2],[.1,-.2,-.9]];
        double[][] Softmax() => logits.Select(v =>
        {
            budget.Check();
            double sum = v.Sum(Math.Exp);
            return v.Select(z => Math.Exp(z) / sum).ToArray();
        }).ToArray();
        var p = Softmax();
        var aligned = Align(variants, Single(p), budget);
        if (aligned.Divergence < 1e-3) throw new InvalidDataException("Insufficient test disagreement.");
        double ce = -Enumerable.Range(0,6).Average(i => Math.Log(p[i][Array.IndexOf(ids[i], 1)]));
        Near(ce + aligned.Divergence, Objective(p), 1e-6, "CE plus KL");
        var reversed = Align(variants.Reverse().ToArray(), Single(p).Reverse().ToArray(), budget);
        Near(aligned.Divergence, reversed.Divergence, 1e-7, "Order invariance");
        const double h = 1e-4;
        for (int i = 0; i < 6; i++)
        {
            budget.Check();
            for (int j = 0; j < 3; j++)
            {
                Near(aligned.Targets[i][j], reversed.Targets[5-i][j], 1e-7, "Reordered consensus");
                double z = logits[i][j];
                logits[i][j] = z + h;
                double plus = Objective(Softmax());
                logits[i][j] = z - h;
                double minus = Objective(Softmax());
                logits[i][j] = z;
                double gradient = (2 * p[i][j] - variants[i].Target[j] - aligned.Targets[i][j]) / 6;
                Near(gradient, (plus - minus) / (2*h), 2e-7, "Logit derivative");
            }
        }
        void Reject(TrainingRow[] rows, float[][] bad)
        {
            budget.Check();
            try { Align(rows, bad, budget); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Invalid consensus input accepted.");
        }
        Reject(variants[..5], invariant[..5]);
        Reject([variants[1], ..variants[1..]], invariant);
        Reject([variants[0] with { Target = [1,0,0] }, ..variants[1..]], invariant);
        Reject([variants[0] with { Split = "development" }, ..variants[1..]], invariant);
        Reject([variants[0] with { RecordId = "other" }, ..variants[1..]], invariant);
        Reject(variants, [[0f,.5f,.5f], ..invariant[1..]]);
        Reject(variants, [[.3f,.3f,.3f], ..invariant[1..]]);
        Reject(variants, [[float.NaN,.5f,.5f], ..invariant[1..]]);
        Console.WriteLine("PASS consensus mapping, zero loss, scalar CE + KL, 18 finite differences, order invariance and invalid inputs.");
        if (!gpu) return;

        // Three position-specific marker tokens deliberately induce disagreement.
        // The first token varies with the first candidate's ID. No corpus examples are used.
        var config = new ModernBertConfig
        {
            VocabularySize = 8, HiddenSize = 4, IntermediateSize = 6, LayerCount = 2,
            HeadCount = 2, MaxTokens = 4, GlobalAttentionEvery = 2, LocalAttention = 2
        };
        int seed = 17;
        float[] Values(int n, float scale = .12f) => Enumerable.Range(0, n).Select(_ =>
        {
            budget.Check();
            seed = unchecked(seed * 1664525 + 1013904223);
            return ((seed & 65535) / 65535f - .5f) * scale;
        }).ToArray();
        var weights = new ModernBertWeights
        {
            TokenEmbeddings = Values(32), EmbeddingNorm = [1,.9f,1.1f,.95f], FinalNorm = [1,1.1f,.9f,1],
            Layers = Enumerable.Range(0,2).Select(i => new ModernBertLayerWeights
            {
                AttentionNorm = i == 0 ? null : [.9f,1,1.1f,1], Qkv = Values(48), AttentionOutput = Values(16),
                MlpNorm = [1,.95f,1.05f,1], MlpUp = Values(48), MlpDown = Values(24)
            }).ToArray()
        };
        var head = Values(12, .8f);
        using var device = CudaDevice.Open(0);
        var baseline = device.GetMemorySnapshot();
        CudaFullEncoderTrainer Trainer() => new(device, config, weights, head, 64UL * 1024 * 1024, budget.Token);
        var examples = variants.Select((r,i) => new FullEncoderExample([4 + ids[i][0],1,2,3], [1,2,3], r.Type, r.Target)).ToArray();
        double[][] Predictions(CudaFullEncoderTrainer t) => examples.Select(x =>
        {
            budget.Check();
            return t.Evaluate(x.Ids, x.Markers, x.Type, x.Target, budget.Token).Probabilities.Select(v => (double)v).ToArray();
        }).ToArray();
        double PerturbedLoss()
        {
            budget.Check();
            using var perturbed = Trainer();
            return Objective(Predictions(perturbed));
        }
        float[] dHead, dNorm;
        using (var trainer = Trainer())
        {
            var probabilities = Predictions(trainer);
            var consensus = Align(variants, Single(probabilities), budget);
            if (consensus.Divergence < 1e-5) throw new InvalidDataException("GPU fixture lacks disagreement.");
            var mixed = examples.ToArray();
            var factors = Enumerable.Repeat(1f, 6).ToArray();
            var totals = new ConsistencyTotals();
            double correction = totals.Prepare(variants.Select(r => (r,1f)).ToArray(), mixed, factors, trainer, budget);
            Near(correction, consensus.Entropy, 1e-6, "Entropy correction");
            var report = totals.Report(1);
            if (report is not { Groups: 1, Forwards: 6, Tokens: 24 } || factors.Any(x => x != 2f))
                throw new InvalidDataException("Consensus weighting or forward count changed.");
            Near(report.WeightedPenalty, consensus.Divergence, 1e-6, "Weighted penalty");
            var result = trainer.BackwardWeightedBatch(mixed, factors, 30, budget.Token);
            Near(result.Loss - correction, Objective(probabilities), 3e-6, "GPU CE + KL");
            dHead = trainer.ReadParameter("head.linear.weight", true);
            dNorm = trainer.ReadParameter("model.final_norm.weight", true);
        }
        void CheckParameter(string label, float[] values, float[] gradient)
        {
            budget.Check();
            int index = Enumerable.Range(0, gradient.Length).MaxBy(i => Math.Abs(gradient[i]));
            if (Math.Abs(gradient[index]) < .001f) throw new InvalidDataException("Vanishing fixture derivative.");
            float before = values[index];
            const float delta = .005f;
            try
            {
                values[index] = before + delta;
                double plus = PerturbedLoss();
                values[index] = before - delta;
                double minus = PerturbedLoss();
                double numerical = (plus - minus) / (2 * delta);
                Near(gradient[index], numerical, 8e-5 + .002 * Math.Abs(numerical), label);
                Console.WriteLine($"PASS GPU {label}[{index}] analytic={gradient[index]:R} finiteDifference={numerical:R}");
            }
            finally { values[index] = before; }
        }
        CheckParameter("head.linear.weight", head, dHead);
        CheckParameter("model.final_norm.weight", weights.FinalNorm, dNorm);
        Reclaimed(device, baseline);
    }
}
