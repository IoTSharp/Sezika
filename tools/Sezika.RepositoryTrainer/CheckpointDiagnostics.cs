using System.Diagnostics;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record DiagnosticGroup(string Source, string? Type, string? Language, int Rows, int Families,
    int OneHotRows, double CrossEntropy, double UniformCrossEntropy, double MeanSquaredDistributionDistance,
    int TargetTies, int PredictionTies, int UniqueTargets, int TopMatches, int FirstCandidateMatches,
    int FirstCandidatePredictions, int Rotations, int ComparableRotations, int ChangedCandidate,
    double? MeanRotationTotalVariation, int BooleanPositiveTargets, int BooleanPositiveMatches,
    int BooleanNegativeTargets, int BooleanNegativeMatches);

internal sealed record CheckpointDiagnostic(string Status, string RunId, InputIdentity Inputs, long Updates,
    string CursorSha256, string CheckpointSha256, string WeightsSha256, string GpuUuid,
    int ProcessId, DateTime ProcessStartUtc, string SampleSha256, long DevelopmentRecords, int SampleRows,
    double SourceMacroCrossEntropy, double SourceMacroUniformCrossEntropy, DiagnosticGroup[] Sources,
    DiagnosticGroup[] Slices, bool QualityAccepted, bool Calibrated);

internal sealed record DiagnosticCheckReceipt(string Status, int Checks, bool RealCheckpointEvaluated);

[JsonSerializable(typeof(CheckpointDiagnostic))]
[JsonSerializable(typeof(DiagnosticCheckReceipt))]
internal partial class DiagnosticJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    private sealed record Probe(string Source, TrainingRow Row, string Priority);
    private sealed record Observation(Probe Item, FullEncoderPrediction Original, FullEncoderPrediction? Rotated);

    // Reuse only the development split. A separate salt keeps model selection independent
    // of the final package sampler, although both can see the same development records.
    private static Probe[] SampleDevelopment(IEnumerable<(TrainingRow Row, string Source, bool Excluded)> rows,
        long expected, int limit, RunBudget budget)
    {
        if (expected is < 1 or > MaximumRecords || limit is < 1 or > 32)
            throw new InvalidDataException("Development sample bounds.");
        var queues = new Dictionary<string, PriorityQueue<Probe, string>>(StringComparer.Ordinal);
        var reverse = Comparer<string>.Create((a, b) => string.CompareOrdinal(b, a));
        long accepted = 0, physical = 0;
        foreach (var (row, source, excluded) in rows)
        {
            budget.Check();
            if (++physical > MaximumRecords || row.Split != "development")
                throw new InvalidDataException("Expected bounded development shards only.");
            if (physical % 100000 == 0) Console.WriteLine($"development scanned={physical},accepted={accepted}/{expected}");
            if (excluded) continue;
            if (++accepted > expected || string.IsNullOrWhiteSpace(source)) throw new InvalidDataException("Development source/count differs.");
            if (!queues.TryGetValue(source, out var queue))
            {
                if (queues.Count >= 128) throw new InvalidDataException("Development source bound 128.");
                queues.Add(source, queue = new(reverse));
            }
            var key = Data.Hash("checkpoint-development-v1\n" + source + "\n" + row.RecordId);
            if (queue.Count == limit)
            {
                if (!queue.TryPeek(out _, out var worst) || string.CompareOrdinal(key, worst) >= 0) continue;
                queue.Dequeue();
            }
            queue.Enqueue(new(source, row, key), key);
        }
        if (accepted != expected) throw new InvalidDataException("Incomplete development denominator.");
        var probes = queues.Values.SelectMany(q => q.UnorderedItems.Select(x => x.Element))
            .OrderBy(x => x.Priority, StringComparer.Ordinal).ToArray();
        if (probes.Select(x => x.Priority).Distinct(StringComparer.Ordinal).Count() != probes.Length)
            throw new InvalidDataException("Duplicate selected development identity.");
        return probes;
    }

    private static int UniqueMaximum(float[] values, int count)
    {
        if (count is < 2 or > 32 || values.Length != count ||
            values.Any(v => !float.IsFinite(v) || v < 0 || v > 1) || Math.Abs(values.Sum(v => (double)v) - 1) > 2e-5)
            throw new InvalidDataException("Invalid diagnostic distribution.");
        var maximum = values.Max();
        return values.Count(v => v == maximum) == 1 ? Array.IndexOf(values, maximum) : -1;
    }

    private static DiagnosticGroup Summarize(string source, string? type, string? language,
        IEnumerable<Observation> observations, RunBudget budget)
    {
        var families = new HashSet<string>(StringComparer.Ordinal);
        int rows = 0, oneHot = 0, targetTies = 0, predictionTies = 0, matches = 0, first = 0, predictedFirst = 0;
        int rotations = 0, comparable = 0, changed = 0, positives = 0, negatives = 0, tp = 0, tn = 0;
        double loss = 0, uniform = 0, distance = 0, variation = 0;
        foreach (var (item, prediction, rotated) in observations)
        {
            budget.Check();
            var row = item.Row;
            if (++rows > 128 || source != item.Source || row.Split != "development" ||
                (row.Type == MarkerQuestionType.Choice) != (rotated != null) ||
                !double.IsFinite(prediction.Loss) || prediction.Loss < 0)
                throw new InvalidDataException("Inconsistent development group.");
            var n = row.Candidates.Length;
            var truth = UniqueMaximum(row.Target, n);
            var guess = UniqueMaximum(prediction.Probabilities, n);
            families.Add(row.Family);
            if (row.Target.All(v => v is 0 or 1)) oneHot++;
            loss += prediction.Loss;
            uniform += Math.Log(n);
            if (truth < 0) targetTies++;
            if (guess < 0) predictionTies++;
            if (truth >= 0 && truth == guess) matches++;
            if (truth == 0) first++;
            if (guess == 0) predictedFirst++;
            if (row.Type == MarkerQuestionType.Boolean)
            {
                if (truth == 1) { positives++; if (guess == 1) tp++; }
                if (truth == 0) { negatives++; if (guess == 0) tn++; }
            }
            if (rotated != null)
            {
                rotations++;
                var alternate = UniqueMaximum(rotated.Probabilities, n);
                if (guess >= 0 && alternate >= 0)
                {
                    comparable++;
                    // Workflow.Sequence validates the exact one-place left rotation of IDs.
                    if (guess != (alternate + 1) % n) changed++;
                }
            }
            for (var i = 0; i < n; i++)
            {
                var p = (double)prediction.Probabilities[i];
                distance += (p - row.Target[i]) * (p - row.Target[i]);
                if (rotated != null) variation += Math.Abs(p - rotated.Probabilities[(i + n - 1) % n]) / 2;
            }
        }
        if (rows == 0) throw new InvalidDataException("Empty development group.");
        return new(source, type, language, rows, families.Count, oneHot, loss / rows, uniform / rows, distance / rows,
            targetTies, predictionTies, rows - targetTies, matches, first, predictedFirst, rotations, comparable, changed,
            rotations == 0 ? null : variation / rotations, positives, tp, negatives, tn);
    }

    internal static void DiagnoseCheckpoint(string planPath, string root, string cursorSha, string output,
        string? gpu, RunBudget budget)
    {
        var destination = Path.GetFullPath(output);
        _ = Data.Within(Path.GetDirectoryName(destination)!, Path.GetFileName(destination));
        var checkpointDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        if (File.Exists(output) || Directory.Exists(output) ||
            destination.StartsWith(checkpointDirectory, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Use a fresh report outside the checkpoint.");
        var cursorPath = Data.Within(root, "corpus-cursor.json");
        var cpPath = Data.Within(root, "checkpoint.json");
        if (Data.FileHash(cursorPath, budget) != cursorSha)
            throw new InvalidDataException("Pinned intermediate cursor differs.");
        var cursor = Assets.Read(cursorPath, CorpusWorkflowJson.Default.CorpusCursorReceipt);
        var cp = Assets.Read(cpPath, TrainerJson.Default.CheckpointReceipt);
        var plan = Plan(planPath, budget, out var planSha);
        var corpus = new Corpus(plan.CorpusRoot, plan.CorpusManifestSha256, plan.CorpusBindingsSha256, budget);
        if (corpus.Manifest.Pilot) throw new InvalidDataException("Pilot corpus cannot stand in for the checkpoint corpus.");
        var lengths = Lengths(plan, corpus, budget);
        var inputs = Identity(plan, planSha, corpus, IndependentModelLoader.ConvertedEncoderSha256, IndependentModelLoader.TokenizerSha256);
        var completed = Resume(root, plan, inputs, budget);
        if (cp.CompletedUpdates != completed || cp.Inputs != inputs || cursor.CompletedUpdates != completed ||
            Data.FileHash(cpPath, budget) != cursor.CheckpointReceiptSha256)
            throw new InvalidDataException("Checkpoint changed during admission.");
        var tokenizerPath = Data.Within(plan.BaseModelRoot, "tokenizer/tokenizer.json");
        if (Data.FileHash(tokenizerPath, budget) != inputs.TokenizerSha256) throw new InvalidDataException("Tokenizer differs.");
        var tokenizer = new TokenizerJson(tokenizerPath, budget.Token);
        var sample = SampleDevelopment(corpus.Rows(budget, splitFilter: "development"),
            lengths.Development, plan.ValidationPerSource, budget);
        var fingerprint = Data.Hash(corpus.ManifestSha256 + "\n" + string.Join("\n", sample.Select(p => p.Priority)));
        var results = new List<Observation>(sample.Length);
        using var file = new TensorFile(Data.Within(root, "weights.safetensors"), cp.WeightsSha256, budget);
        var weights = Assets.LoadWeights(file, cp.Config, budget, out var head);
        try
        {
            using var device = Device(plan, gpu);
            var baseline = device.GetMemorySnapshot();
            GpuAdmission.RequireMemory(baseline.FreeBytes, plan.MaximumOwnedBytes);
            using (var trainer = new CudaFullEncoderTrainer(device, cp.Config, weights, head, plan.MaximumOwnedBytes, budget.Token))
            {
                FullEncoderPrediction Predict(TrainingRow row, bool rotate)
                {
                    budget.Check();
                    var input = Workflow.Sequence(tokenizer, row, plan.MaximumTokens, rotate, budget, plan.SchemaVersion is 3 or 4);
                    return trainer.Evaluate(input.Sequence.TokenIds, input.Sequence.MarkerPositions, row.Type, input.Target, budget.Token);
                }
                foreach (var item in sample)
                {
                    var first = Predict(item.Row, false);
                    var rotated = item.Row.Type == MarkerQuestionType.Choice ? Predict(item.Row, true) : null;
                    results.Add(new(item, first, rotated));
                    if (results.Count % 10 == 0 || results.Count == sample.Length)
                        Console.WriteLine($"development GPU forward={results.Count}/{sample.Length}");
                }
            }
            Reclaimed(device, baseline);
        }
        finally { Assets.ClearWeights(weights); Array.Clear(head); }
        if (Data.FileHash(cursorPath, budget) != cursorSha || Data.FileHash(cpPath, budget) != cursor.CheckpointReceiptSha256)
            throw new InvalidDataException("Snapshot changed while evaluating.");
        var sources = results.GroupBy(x => x.Item.Source, StringComparer.Ordinal)
            .Select(g => Summarize(g.Key, null, null, g, budget)).ToArray();
        var slices = results.GroupBy(x => (x.Item.Source, x.Item.Row.Type, x.Item.Row.Language))
            .Select(g => Summarize(g.Key.Source, g.Key.Type.ToString(), g.Key.Language, g, budget)).ToArray();
        using var process = Process.GetCurrentProcess();
        budget.Check();
        Data.WriteNew(output, new CheckpointDiagnostic("PASS_intermediate_development_GPU_forward_only", plan.RunId,
            inputs, completed, cursorSha, cursor.CheckpointReceiptSha256, cp.WeightsSha256, GpuUuid(plan, gpu),
            process.Id, process.StartTime.ToUniversalTime(), fingerprint, lengths.Development, results.Count,
            sources.Average(s => s.CrossEntropy), sources.Average(s => s.UniformCrossEntropy), sources, slices,
            false, false), DiagnosticJson.Default.CheckpointDiagnostic);
    }

    internal static void DiagnosticChecks(string output, RunBudget budget)
    {
        int checks = 0;
        void Check(bool ok)
        {
            budget.Check();
            if (!ok) throw new InvalidDataException($"Diagnostic check {checks + 1} failed.");
            checks++;
        }
        void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { Check(true); return; }
            throw new InvalidDataException("Invalid diagnostic input passed.");
        }
        var row = new TrainingRow("a", Data.Hash("family"), "id", "development", "en", MarkerQuestionType.Choice,
            "state", "pick", [new("a","A"), new("b","B"), new("c","C")], [0, 1, 0], Data.Hash("line"), 1);
        var single = SampleDevelopment([(row, "s", false)], 1, 1, budget).Single();
        Check(single.Row == row);
        var observation = new Observation(single, new(0.4, [0.1f, 0.7f, 0.2f]), new(0.4, [0.7f, 0.2f, 0.1f]));
        DiagnosticGroup Metric(params Observation[] cases) => Summarize("s", null, null, cases, budget);
        var result = Metric(observation);
        Check(result.TopMatches == 1 && result.FirstCandidateMatches == 0 && result.UniqueTargets == 1);
        Check(result.ComparableRotations == 1 && result.ChangedCandidate == 0 && result.MeanRotationTotalVariation == 0);
        Check(Math.Abs(result.MeanSquaredDistributionDistance - 0.14) < 1e-6 && result.UniformCrossEntropy == Math.Log(3));
        var position = observation with { Rotated = observation.Original };
        Check(Metric(position) is { ChangedCandidate: 1, MeanRotationTotalVariation: > 0.59 and < 0.61 });
        var tie = observation with { Item = single with { Row = row with { Target = [0.5f, 0.5f, 0] } },
            Original = new(1, [0, 0.5f, 0.5f]) };
        Check(Metric(tie) is { TargetTies: 1, PredictionTies: 1, TopMatches: 0, UniqueTargets: 0, ComparableRotations: 0 });
        Check(Metric(tie, observation) is { Families: 1, OneHotRows: 1, Rows: 2, UniqueTargets: 1 });
        var boolean = row with { Type = MarkerQuestionType.Boolean, Candidates = [new("false","no"), new("true","yes")], Target = [0.1f, 0.9f] };
        var alwaysFalse = new Observation(single with { Row = boolean }, new(2, [1, 0]), null);
        Check(Metric(alwaysFalse) is { BooleanPositiveTargets: 1, BooleanPositiveMatches: 0, FirstCandidateMatches: 0, Rotations: 0 });
        Check(Metric(alwaysFalse with { Item = single with { Row = boolean with { Target = [1, 0] } } })
            is { BooleanNegativeMatches: 1, FirstCandidateMatches: 1 });
        (TrainingRow, string, bool)[] rows = [(row, "s", false), (row with { RecordId = "b" }, "s", false),
            (row, "t", false), (row with { RecordId = "excluded" }, "u", true)];
        var sample = SampleDevelopment(rows, 3, 1, budget);
        Check(sample.Length == 2 && sample.Select(x => x.Source).ToHashSet().SetEquals(["s", "t"]));
        Check(sample.SequenceEqual(SampleDevelopment(rows.Reverse(), 3, 1, budget)));
        Reject(() => SampleDevelopment(rows, 4, 1, budget));
        Reject(() => SampleDevelopment([(row with { Split = "train" }, "s", false)], 1, 1, budget));
        Reject(() => Metric(observation with { Rotated = null }));
        Reject(() => Metric(observation with { Original = new(1, [float.NaN, 0, 1]) }));
        Reject(() => Metric(observation with { Rotated = new(1, [0, 1]) }));
        Data.WriteNew(output, new DiagnosticCheckReceipt("PASS_synthetic_development_metrics_only", checks, false),
            DiagnosticJson.Default.DiagnosticCheckReceipt);
        Console.WriteLine($"synthetic diagnostic checks={checks},real checkpoint=NOT_RUN");
    }
}
