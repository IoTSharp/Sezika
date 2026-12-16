using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record PredictionChanges(int Unchanged, int TrueToFalse, int FalseToTrue, int ToTie, int FromTie,
    int GainedCorrect, int LostCorrect, int ProbabilityIncreased, int ProbabilityDecreased,
    double FirstMeanPTrue, double SecondMeanPTrue, double MeanDeltaPTrue, double MeanAbsoluteDeltaPTrue,
    double? MeanDeltaOnPositive, double? MeanDeltaOnNegative);
internal sealed record ComparedSample(string SampleSha256, BooleanMetrics First, BooleanMetrics Second,
    PredictionChanges Changes);
internal sealed record BiasComparison(string Status, InputIdentity Inputs, string TrainingBinarySha256,
    string FirstReportSha256, string SecondReportSha256, string FirstCursorSha256, string SecondCursorSha256,
    BiasProgress FirstProgress, BiasProgress SecondProgress, ComparedSample V4Subset32, ComparedSample All913,
    bool ExperimentalOnly, bool QualityAccepted, bool Calibrated);

[JsonSerializable(typeof(BiasComparison))]
internal partial class ComparisonJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    private static ComparedSample ComparePredictions(BooleanPrediction[] first, BooleanPrediction[] second, RunBudget budget)
    {
        if (first.Length is < 1 or > BoolQRows || first.Length != second.Length)
            throw new InvalidDataException("Different or empty paired samples.");
        int same = 0, down = 0, up = 0, toTie = 0, fromTie = 0, gain = 0, loss = 0, increased = 0, decreased = 0;
        double aSum = 0, bSum = 0, magnitude = 0, pos = 0, neg = 0;
        for (int i = 0; i < first.Length; i++)
        {
            budget.Check();
            var a = first[i];
            var b = second[i];
            if (a.RecordSha256 != b.RecordSha256 || a.Truth != b.Truth)
                throw new InvalidDataException("Paired record or label mismatch.");
            if (a.Prediction == b.Prediction) same++;
            else if (b.Prediction == null) toTie++;
            else if (a.Prediction == null) fromTie++;
            else if (a.Prediction == true) down++;
            else up++;
            bool won = b.Prediction == b.Truth, wasCorrect = a.Prediction == a.Truth;
            if (won && !wasCorrect) gain++;
            if (!won && wasCorrect) loss++;
            double diff = (double)b.PTrue - a.PTrue;
            if (diff > 0) increased++;
            if (diff < 0) decreased++;
            if (a.Truth) pos += diff;
            else neg += diff;
            aSum += a.PTrue;
            bSum += b.PTrue;
            magnitude += Math.Abs(diff);
        }
        var x = MeasureBoolean(first, budget);
        var y = MeasureBoolean(second, budget);
        if (same + down + up + toTie + fromTie != x.Rows ||
            y.TruePositive + y.TrueNegative - x.TruePositive - x.TrueNegative != gain - loss)
            throw new InvalidDataException("Prediction changes do not reconcile.");
        var sample = Data.Hash("boolq-development-v1\n" + string.Join("\n",
            first.Select(p => p.RecordSha256 + (p.Truth ? "=1" : "=0")).Order(StringComparer.Ordinal)));
        return new(sample, x, y, new(same, down, up, toTie, fromTie, gain, loss, increased, decreased,
            aSum / x.Rows, bSum / x.Rows, (bSum - aSum) / x.Rows, magnitude / x.Rows,
            x.Positives == 0 ? null : pos / x.Positives, x.Negatives == 0 ? null : neg / x.Negatives));
    }

    internal static int CompareBias(string[] args)
    {
        if (args.Length != 9 || !int.TryParse(args[7], out int seconds) || seconds is < 1 or > 300)
            throw new ArgumentException("compare rows first-report first-sha second-report second-sha output seconds cancel-file");
        using var budget = new RunBudget(seconds, args[8]);
        var destination = Path.GetFullPath(args[6]);
        _ = Data.Within(Path.GetDirectoryName(destination)!, Path.GetFileName(destination));
        if (Path.Exists(destination)) throw new IOException("Use a fresh comparison report.");
        var rows = BiasRows.Load(args[1], BiasPackage, budget);
        var dev = rows.Where(r => r is { Split: "development", Source.Dataset: BiasRows.BoolQ }).ToArray();
        if (dev.Length != BoolQRows || dev.Count(BooleanTruth) != 544)
            throw new InvalidDataException("Expected the complete fixed 913-row BoolQ cohort.");
        // The v4 sampler has one independent queue per source. Other sources cannot change this queue.
        var subset = SampleDevelopment(dev.Select(r => (r, BiasRows.BoolQ, false)), dev.Length, PerSource, budget);
        if (subset.Length != PerSource || subset.Count(s => BooleanTruth(s.Row)) != 17)
            throw new InvalidDataException("The v4 BoolQ cohort must contain 17 positive and 15 negative rows.");
        var stream = BiasSchedule.Build(rows, "sqrt", budget);
        var order = Data.Hash(string.Join("\n", stream.Select(x => x.Row.RecordId)));
        BiasResult Read(string path, string sha)
        {
            if (new FileInfo(path).Length is < 1 or > 1048576 || Data.FileHash(path, budget) != sha)
                throw new InvalidDataException("Expected SHA-pinned bounded comparison input.");
            var r = Assets.Read(path, ExperimentJson.Default.BiasResult);
            var expected = new InputIdentity(Data.Hash("bias-v5-17-sqrt-b8\n" + r.BinarySha256 + "\n" +
                r.Device.Uuid + "\nactive-mean-unicode-1e-5-1e-3-wd0.01"), BiasPackage, BiasPackage,
                IndependentModelLoader.ConvertedEncoderSha256, IndependentModelLoader.TokenizerSha256, order,
                CudaFullEncoderTrainer.BackwardManifestSha256);
            if (r is not { Mode: "evaluate", Arm: "sqrt", BatchSize: 8, InitialUpdates: > 0,
                BoolQ.Predictions.Length: BoolQRows, CursorSha256.Length: 64, BinarySha256.Length: 64,
                ExperimentalOnly: true, QualityAccepted: false, Calibrated: false } ||
                r.Inputs != expected || r.Progress != ProgressAt(stream, 8, r.InitialUpdates, budget) ||
                Data.FileHash(path, budget) != sha)
                throw new InvalidDataException("Evaluation recipe, inputs, optimizer clocks or counts differ.");
            // Both reports must follow the frozen package's exact order. Validate each label, ID,
            // probability and decision before trusting any saved metric, including the logit delta.
            for (int i = 0; i < dev.Length; i++)
            {
                var p = r.BoolQ.Predictions[i];
                if (ObserveBoolean(dev[i], _ => new(p.CrossEntropy, [p.PFalse, p.PTrue]), budget) != p)
                    throw new InvalidDataException($"Invalid prediction or unexpected BoolQ identity at {i}.");
                if ((i + 1) % 256 == 0 || i == dev.Length - 1)
                    Console.WriteLine($"Checked step={r.InitialUpdates} rows={i + 1}/{dev.Length}");
            }
            return r;
        }
        var first = Read(args[2], args[3]);
        var second = Read(args[4], args[5]);
        if (first.InitialUpdates >= second.InitialUpdates || first.Inputs != second.Inputs ||
            first.Device != second.Device || first.BinarySha256 != second.BinarySha256 ||
            first.CursorSha256 == second.CursorSha256 || first.MaximumTokens != second.MaximumTokens)
            throw new InvalidDataException("Use two increasing checkpoints from the same training run.");
        var a = first.BoolQ!;
        var b = second.BoolQ!;
        var full = ComparePredictions(a.Predictions, b.Predictions, budget);
        if (full.SampleSha256 != a.SampleSha256 || full.SampleSha256 != b.SampleSha256 ||
            full.First != a.Metrics || full.Second != b.Metrics)
            throw new InvalidDataException("Stored sample identity or aggregate metrics do not reproduce.");
        var indexes = dev.Select((row, i) => (row.RecordId, i)).ToDictionary(x => x.RecordId, x => x.i, StringComparer.Ordinal);
        BooleanPrediction[] Pick(BooleanDiagnostics d) =>
            subset.Select(x => d.Predictions[indexes[x.Row.RecordId]]).ToArray();
        var reduced = ComparePredictions(Pick(a), Pick(b), budget);
        budget.Check();
        Data.WriteNew(destination, new BiasComparison("PASS_paired_development_reports_only", first.Inputs,
            first.BinarySha256, args[3], args[5], first.CursorSha256!, second.CursorSha256!,
            first.Progress, second.Progress, reduced, full, true, false, false), ComparisonJson.Default.BiasComparison);
        Console.WriteLine($"Compared {first.InitialUpdates} -> {second.InitialUpdates}, SHA256={Data.FileHash(destination, budget)}");
        return 0;
    }

    internal static void ComparisonChecks(RunBudget budget)
    {
        var a = new BooleanPrediction(Data.Hash("a"), true, true, .25f, .75f, Math.Log(3), Math.Log(4d / 3));
        var b = a with { Prediction = false, PFalse = .75f, PTrue = .25f, LogitMargin = -Math.Log(3), CrossEntropy = Math.Log(4) };
        var tie = a with { RecordSha256 = Data.Hash("b"), Truth = false, Prediction = null,
            PFalse = .5f, PTrue = .5f, LogitMargin = 0, CrossEntropy = Math.Log(2) };
        var won = b with { RecordSha256 = tie.RecordSha256, Truth = false, CrossEntropy = Math.Log(4d / 3) };
        if (ComparePredictions([a], [a], budget).Changes is not { Unchanged: 1, MeanDeltaPTrue: 0, MeanDeltaOnNegative: null } ||
            ComparePredictions([a, tie], [b, won], budget).Changes is not { TrueToFalse: 1, FromTie: 1,
                GainedCorrect: 1, LostCorrect: 1, MeanDeltaPTrue: -.375, MeanAbsoluteDeltaPTrue: .375 } ||
            ComparePredictions([b, won], [a, tie], budget).Changes is not { FalseToTrue: 1, ToTie: 1 })
            throw new InvalidDataException("Incorrect paired count or probability delta.");
        void Reject(BooleanPrediction other)
        {
            try { ComparePredictions([a], [other], budget); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Mismatched paired record accepted.");
        }
        Reject(a with { Truth = false });
        Reject(a with { RecordSha256 = tie.RecordSha256 });
        Console.WriteLine("PASS synthetic paired comparisons=5, real reports=NOT_RUN");
    }
}
