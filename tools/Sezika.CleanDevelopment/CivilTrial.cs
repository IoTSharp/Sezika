using System.Diagnostics;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record CivilMetric(string Source, int Rows, int Hits, double MeanLoss, int? Positives,
    int? PositiveHits, int? NegativeHits, double? MeanPositiveProbability, double? Brier);
internal sealed record CivilArm(string Name, int Steps, int SharedRows, int CivilRows, int CivilFamilies,
    int Examples, int Tokens, double BackwardSeconds, double AdamSeconds, HeadUpdateCounts Clocks,
    string BatchSha256, string HeadSha256, CivilMetric[] Metrics);
internal sealed record CivilReport(string Mode, string Plan, string Package, string Binary, string BaseSha256,
    string TokenizerSha256, string Manifest, string Device, int Driver, int Process, ulong PeakBytes,
    string SharedSha256, string EvaluationSha256, CivilArm[] Arms, bool FormalTrainingAdmitted = false,
    bool QualityAccepted = false);

[JsonSerializable(typeof(CivilReport))]
internal partial class CivilJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    private const string CivilSource = "google/civil_comments";

    // A small paired treatment study. No checkpoint is read or produced, and
    // none of these updates count toward the original 17-source schedule.
    internal static int CivilTrial(string[] args)
    {
        if (args.Length != 9 || !int.TryParse(args[6], out int steps) || steps is not (1 or 32) ||
            args[3].Length != 32 || !args[3].All(char.IsAsciiHexDigit) || Path.Exists(args[5]))
            throw new ArgumentException("civil-trial plan corpus gpu-uuid base fresh-output 1|32 cancel bias-package");
        using var budget = new RunBudget(900, args[7]);
        using var planLock = File.OpenRead(args[1]);
        if (Data.FileHash(args[1], budget) != SourcePlan) throw new InvalidDataException("Expected pinned v5 plan.");
        var plan = Assets.Read(args[1], CorpusWorkflowJson.Default.CorpusRunPlan) with
        {
            CorpusRoot = Path.GetFullPath(args[2]), LengthReportPath = Data.Within(args[2], "lengths.json"),
            BaseModelRoot = Path.GetFullPath(args[4]), ExpectedGpuUuid = args[3], MaximumOwnedBytes = 6000UL << 20
        };
        if (!plan.ExperimentalOnly || plan.SchemaVersion != 5 || plan.Schedule != BatchSchedule)
            throw new InvalidDataException("Expected a private v5 batch plan.");
        var corpus = new Corpus(plan.CorpusRoot, plan.CorpusManifestSha256, plan.CorpusBindingsSha256, budget);
        var lengths = Lengths(plan, corpus, budget);
        var policy = TrainingPolicy(corpus, lengths, budget);
        if (policy.Sha256 != BiasRows.Policy) throw new InvalidDataException("Source policies differ.");
        var rows = BiasRows.Load(args[8], BiasPackage, budget);
        var binary = Data.Hash(string.Join("\n", new[] { "Sezika.CleanDevelopment.dll", "Sezika.Cuda.dll", "Sezika.dll" }
            .Select(name => Data.FileHash(Path.Combine(AppContext.BaseDirectory, name), budget))));
        using var model = IndependentModelLoader.Load(plan.BaseModelRoot, budget.Token);
        if (model.EncoderSha256 != IndependentModelLoader.ConvertedEncoderSha256 ||
            model.TokenizerSha256 != lengths.TokenizerSha256 || model.TokenizerSha256 != IndependentModelLoader.TokenizerSha256)
            throw new InvalidDataException("Unexpected encoder or tokenizer.");

        // Keep one BoolQ anchor per step so all three arms have identical Boolean
        // update clocks even when the entire Civil contribution is omitted.
        var anchors = rows.Where(r => r.Split == "train" && r.Source!.Dataset == BiasRows.BoolQ).ToArray();
        var positives = anchors.Where(r => r.Target[1] == 1).Take(16).ToArray();
        var negatives = anchors.Where(r => r.Target[0] == 1).Take(16).ToArray();
        var prefix = new List<TrainingRow>();
        using (var stream = new CorpusSchedule(corpus, plan, 0, null, budget, lengths.TrainingBySource))
        {
            for (int i = 0; i < 64; i++)
            {
                budget.Check();
                prefix.AddRange(ReadBatch(stream, plan, i, budget));
                if ((i + 1) % 16 == 0) Console.WriteLine($"prefix rows={prefix.Count}/512");
            }
        }
        var other = prefix.Where(r => r.Source!.Dataset is not (CivilSource or BiasRows.BoolQ)).Take(steps).ToArray();
        var civil = prefix.Where(r => r.Source!.Dataset == CivilSource).Take(6 * steps).ToArray();
        if (positives.Length != 16 || negatives.Length != 16 || other.Length != steps || civil.Length != 6 * steps)
            throw new InvalidDataException("Insufficient matched training records.");
        var batches = new EncodedBatch[steps];
        var shared = new List<TrainingRow>();
        for (int i = 0; i < steps; i++)
        {
            budget.Check();
            var anchor = i % 2 == 0 ? positives[i / 2] : negatives[i / 2];
            TrainingRow[] raw = [anchor, other[i], .. civil.AsSpan(i * 6, 6)];
            shared.AddRange(raw.AsSpan(0, 2));
            batches[i] = EncodeBatch(raw, plan, 8 * i, policy, lengths, model.Tokenizer, 0, budget);
            if (!batches[i].Sources.TakeLast(6).All(s => s == CivilSource) ||
                batches[i].Sources.Count(s => s == CivilSource) != 6)
                throw new InvalidDataException("Civil tail alignment changed.");
        }

        var trainRows = shared.Concat(civil).ToArray();
        var families = trainRows.Select(r => r.Family).ToHashSet(StringComparer.Ordinal);
        var states = trainRows.Select(r => BiasRows.StateKey(r.State)).ToHashSet(StringComparer.Ordinal);
        var ids = trainRows.Select(r => r.RecordId).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != trainRows.Length) throw new InvalidDataException("Training exposure duplicated.");
        bool Disjoint(TrainingRow r) => !families.Contains(r.Family) && !states.Contains(BiasRows.StateKey(r.State)) &&
            !ids.Contains(r.RecordId);
        var evaluation = rows.Where(r => r.Split == "development").ToList();
        if (evaluation.Count != 1041 || evaluation.Any(r => !Disjoint(r)))
            throw new InvalidDataException("Development cohort is incomplete or overlaps training.");
        if (steps == 1) evaluation = evaluation.GroupBy(r => r.Source!.Dataset).SelectMany(g => g.Take(2)).ToList();

        // Civil has no local development shard. Reserve a balanced, family-disjoint
        // training-only probe. Never label this diagnostic slice as development.
        int perClass = steps == 1 ? 1 : 32;
        int yes = 0, no = 0, seen = 0;
        var probeStates = new HashSet<string>(StringComparer.Ordinal);
        var probeFamilies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in corpus.Rows(budget, CivilSource, "train").Take(25000))
        {
            budget.Check();
            if (++seen % 2048 == 0) Console.WriteLine($"civil probe scanned={seen} positive={yes} negative={no}");
            var row = item.Row;
            if (item.Excluded || !Disjoint(row) || row.Target[1] == 0.5f ||
                probeFamilies.Contains(row.Family) || probeStates.Contains(BiasRows.StateKey(row.State))) continue;
            bool positive = row.Target[1] > 0.5f;
            if (positive ? yes >= perClass : no >= perClass) continue;
            _ = CheckedRate(row, policy, lengths);
            probeFamilies.Add(row.Family);
            probeStates.Add(BiasRows.StateKey(row.State));
            evaluation.Add(row);
            if (positive) yes++; else no++;
            if (yes == perClass && no == perClass) break;
        }
        if (yes != perClass || no != perClass) throw new InvalidDataException("Balanced Civil probe unavailable.");
        var eval = evaluation.Select(r =>
        {
            budget.Check();
            var x = Workflow.Sequence(model.Tokenizer, r, plan.MaximumTokens, false, budget, true);
            return (Row: r, Input: new FullEncoderExample(x.Sequence.TokenIds, x.Sequence.MarkerPositions, r.Type, x.Target));
        }).ToArray();
        string Fingerprint(IEnumerable<TrainingRow> group) => Data.Hash(string.Join("\n", group.Select(r => r.RecordId)));
        string sharedSha = Fingerprint(shared), evalSha = Fingerprint(evaluation);
        Console.WriteLine($"shared={shared.Count} civil={civil.Length} eval={eval.Length} probe={yes}+{no}");

        var results = new List<CivilArm>();
        using var device = CudaDevice.Open(0);
        if (device.Info.Uuid != plan.ExpectedGpuUuid || device.ProfilingEnabled ||
            device.GetMemorySnapshot().FreeBytes < plan.MaximumOwnedBytes + (384UL << 20))
            throw new InvalidOperationException("Unexpected GPU or insufficient headroom.");

        var output = Directory.CreateDirectory(args[5]).FullName;
        foreach (string arm in new[] { "keep", "quarter", "omit" })
        {
            budget.Check();
            using (var trainer = new CudaFullEncoderTrainer(device, model.Encoder.Config, model.Encoder.Weights, null,
                plan.MaximumOwnedBytes, budget.Token, true, 4, new(GroupSize: 1, ShortCacheRows: 192)))
            {
                int kept = 0, expanded = 0, tokens = 0;
                var keptFamilies = new HashSet<string>(StringComparer.Ordinal);
                var hashes = new List<string>();
                double backward = 0, adam = 0;
                for (int i = 0; i < steps; i++)
                {
                    budget.Check();
                    var batch = batches[i];
                    int total = batch.Examples.Length;
                    var indices = new List<int>(total);
                    for (int j = 0; j < total; j++)
                    {
                        if (j >= total - 6)
                        {
                            string family = civil[i * 6 + j - (total - 6)].Family;
                            // Stable family sampling, independent of labels and position.
                            if (arm == "omit" || (arm == "quarter" && Data.Hash(family)[0] is not (>= '0' and <= '3')))
                                continue;
                            kept++;
                            keptFamilies.Add(family);
                        }
                        indices.Add(j);
                    }
                    var examples = indices.Select(j => batch.Examples[j]).ToArray();
                    // BackwardWeightedBatch divides by the actual number of
                    // expanded examples. Preserve the original 8-row objective.
                    var weights = indices.Select(j => batch.Weights[j] * ((float)indices.Count / total)).ToArray();
                    for (int j = 0; j < indices.Count; j++)
                        if (Math.Abs(weights[j] / indices.Count - batch.Weights[indices[j]] / total) > 1e-7f)
                            throw new InvalidDataException("Common gradient scale changed.");
                    hashes.Add(BatchDigest(batch with { Examples = examples, Weights = weights }, budget));
                    long start = Stopwatch.GetTimestamp();
                    var gradient = trainer.BackwardWeightedBatch(examples, weights, 120, budget.Token);
                    long end = Stopwatch.GetTimestamp();
                    if (!double.IsFinite(gradient.Loss) || gradient.BackwardManifestSha256 != EncoderExperiment.Manifest)
                        throw new InvalidDataException("Invalid gradient or kernel identity.");
                    trainer.ApplyActiveAdamW(plan.EncoderRate, plan.HeadRate, plan.WeightDecay, budget.Token);
                    adam += Stopwatch.GetElapsedTime(end).TotalSeconds;
                    backward += Stopwatch.GetElapsedTime(start, end).TotalSeconds;
                    expanded += examples.Length;
                    tokens += gradient.TokenCount;
                    if (i == 0 || (i + 1) % 8 == 0)
                        Console.WriteLine($"{arm} step={i+1}/{steps} civil={kept} tokens={tokens} reverse={backward:F3}s");
                }
                var clocks = trainer.CompletedHeadUpdates;
                if (trainer.CompletedUpdates != steps || clocks.Boolean != steps ||
                    results.Count > 0 && clocks != results[0].Clocks ||
                    (arm == "keep" && kept != civil.Length) || (arm == "omit" && kept != 0) ||
                    (steps > 1 && arm == "quarter" && (kept == 0 || kept == civil.Length)))
                    throw new InvalidDataException("Exposure or optimizer clocks differ.");
                string Head() => Data.Hash(System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                    trainer.ReadParameter("head.linear.weight").AsSpan()));
                string head = Head();
                var metrics = new List<CivilMetric>();
                foreach (var group in eval.GroupBy(x => x.Row.Source!.Dataset))
                {
                    int count = 0, hits = 0, pos = 0, tp = 0, tn = 0;
                    double loss = 0, probability = 0, brier = 0;
                    bool boolean = group.First().Row.Type == MarkerQuestionType.Boolean;
                    foreach (var (row, x) in group)
                    {
                        budget.Check();
                        if ((group.Key == CivilSource ? row.Split != "train" : row.Split != "development") || !Disjoint(row))
                            throw new InvalidDataException("Evaluation split changed.");
                        var result = trainer.Evaluate(x.Ids, x.Markers, x.Type, x.Target, budget.Token);
                        int predicted = UniqueMaximum(result.Probabilities, x.Target.Length);
                        int target = UniqueMaximum(x.Target, x.Target.Length);
                        if (target < 0 || !double.IsFinite(result.Loss)) throw new InvalidDataException("Ambiguous target or loss.");
                        count++;
                        loss += result.Loss;
                        if (target == predicted) hits++;
                        if (boolean)
                        {
                            if (target == 1) pos++;
                            if (predicted == target) { if (target == 1) tp++; else tn++; }
                            probability += result.Probabilities[1];
                            brier += Math.Pow(result.Probabilities[1] - x.Target[1], 2);
                        }
                        if (count % 128 == 0) Console.WriteLine($"{arm} eval={group.Key} n={count}");
                    }
                    metrics.Add(new(group.Key, count, hits, loss / count, boolean ? pos : null,
                        boolean ? tp : null, boolean ? tn : null, boolean ? probability / count : null,
                        boolean ? brier / count : null));
                    Console.WriteLine($"{arm} {group.Key} hits={hits}/{count} loss={loss/count:F6}");
                }
                if (Head() != head || clocks != trainer.CompletedHeadUpdates || trainer.CompletedUpdates != steps ||
                    metrics.Count != 4 || metrics.Sum(m => m.Rows) != eval.Length)
                    throw new InvalidDataException("Evaluation modified the model or omitted rows.");
                results.Add(new(arm, steps, shared.Count, kept, keptFamilies.Count, expanded, tokens, backward, adam,
                    clocks, Data.Hash(string.Join("\n", hashes)), head, metrics.ToArray()));
            }
            var memory = device.GetMemorySnapshot();
            if (memory.OwnedBytes != 0 || memory.LoadedModuleCount != 0 || memory.ReleaseFailureCount != 0 ||
                memory.PeakOwnedBytes > plan.MaximumOwnedBytes)
                throw new InvalidOperationException("GPU cleanup or budget failed.");
            var report = new CivilReport("private-civil-ablation-v1", SourcePlan, BiasPackage, binary, model.EncoderSha256,
                model.TokenizerSha256, EncoderExperiment.Manifest, device.Info.Uuid, device.Info.DriverVersion,
                Environment.ProcessId, memory.PeakOwnedBytes, sharedSha, evalSha, results.ToArray());
            var path = Data.Within(output, results.Count == 3 ? "result.json" : arm + ".json");
            Data.WriteNew(path, report, CivilJson.Default.CivilReport);
            Console.WriteLine($"arm={arm} SHA={Data.FileHash(path, budget)}");
        }
        return 0;
    }
}
