using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record LanguageTransferReport(string Command, string RunId, InputIdentity Inputs, string Device,
    int Pid, DateTime StartedUtc, string TrainerSha256, string EvaluatorSha256, string CheckpointSha256,
    string WeightsSha256, long CompletedUpdates, int AdaptationUpdates, string StateEncoding,
    string IntentSha256, string ReasoningSha256, string PanelsSha256, string EvaluationSample,
    int DevelopmentRows, int Forwards, int MaximumLength, OpenSetGroup[] Development,
    bool QualityAccepted, bool Calibrated)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? AdditionalLanguagesSha256 { get; init; }
}

[JsonSerializable(typeof(LanguageTransferReport))]
internal partial class LanguageTransferJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    private const string MassiveDigest = "9db79b339c19f2f1ad7261a61250e64c5dbb97a9279536e0d2c83395f20b9e70";
    private const string PanelsDigest = "45aef578593505780191b1a8171b80930d933d50483100947986e5bcd21ff598";
    private const string AdditionalDigest = "196fc3cf29d99e849a466bcee9bcedf84873367760df608f3b7784eec9f1686a";

    private static (TrainingRow[] Dev, string Order, string Sample) TransferRows(string root, string run, RunBudget budget,
        string? additional = null)
    {
        // The two arms alter choices but not the record IDs or their training order.
        var (trained, prior) = MultilingualRows(root, MassiveDigest, run=="decision-20261215-r6", budget, out _,
            run switch { Hybrid17 => 17, Hybrid43 => 43, _ => null });
        var (_, open) = OpenRows(root, budget);
        var panels = Data.Within(root, "bank-panels.jsonl");
        if (Data.FileHash(panels, budget) != PanelsDigest)
            throw new InvalidDataException("Banking77 12-class panel digest differs.");

        static string State(TrainingRow r) => r.State.Normalize().Trim().ToUpperInvariant();
        var ids = trained.Select(r => r.RecordId).ToHashSet(StringComparer.Ordinal);
        var families = trained.Select(r => r.Family).ToHashSet(StringComparer.Ordinal);
        var states = trained.Select(State).ToHashSet(StringComparer.Ordinal);
        void CheckHeldOut(TrainingRow row)
        {
            budget.Check();
            if (row.Split != "development" || row.Type != MarkerQuestionType.Choice ||
                row.Language != "en" || row.Target.Any(v => v is not (0 or 1)) ||
                !ids.Add(row.RecordId) || !families.Add(row.Family) || !states.Add(State(row)))
                throw new InvalidDataException($"Unexpected or overlapping development record {row.RecordId}.");
        }

        foreach (var row in open) CheckHeldOut(row);
        var bank = new List<TrainingRow>(96);
        var bankFamilies = new HashSet<string>(StringComparer.Ordinal);
        var bankStates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(panels).Take(385))
        {
            budget.Check();
            var row = JsonSerializer.Deserialize(line, TrainerJson.Default.TrainingRow)
                ?? throw new InvalidDataException("Banking77 record missing.");
            Corpus.Validate(row);
            if (row.Source?.Dataset != "PolyAI-LDN/task-specific-datasets" || row.Source.OriginalSplit != "train" ||
                row.Candidates.Length != 12 || !bankFamilies.Add(row.Family) || !bankStates.Add(State(row)))
                throw new InvalidDataException("Unexpected Banking77 source or repeated panel family.");
            // These 288 support examples are explicitly excluded from zero-shot evaluation.
            if (row.Split == "development")
            {
                CheckHeldOut(row);
                bank.Add(row);
            }
            if (bankFamilies.Count % 128 == 0) Console.WriteLine($"bank panel scan={bankFamilies.Count}/384");
        }
        var byLabel = bank.GroupBy(r => r.Candidates[Array.IndexOf(r.Target, 1f)].Id).ToArray();
        if (open.Length != 256 || bankFamilies.Count != 384 || bank.Count != 96 ||
            byLabel.Length != 12 || byLabel.Any(group => group.Count() != 8))
            throw new InvalidDataException("Transfer development denominator differs.");
        var held = open.Concat(bank).ToArray();
        if (additional != null)
        {
            if (Data.FileHash(additional,budget) != AdditionalDigest)
                throw new InvalidDataException("Additional language digest differs.");
            var extra = new List<TrainingRow>(128);
            var labels = prior[0].Candidates.OrderBy(c=>c.Id,StringComparer.Ordinal).ToArray();
            families.UnionWith(prior.Select(r=>r.Family));
            states.UnionWith(prior.Select(State));
            ids.UnionWith(prior.Select(r=>r.RecordId));
            foreach (var line in File.ReadLines(additional).Take(129))
            {
                budget.Check();
                var row = JsonSerializer.Deserialize(line,TrainerJson.Default.TrainingRow) ?? throw new InvalidDataException();
                Corpus.Validate(row);
                if (row.Split!="development" || row.Language is not ("ja" or "de") ||
                    row.Source?.Dataset!=MultiSource || row.Source.Revision!="1.1" || row.Source.OriginalSplit!="dev" ||
                    row.Family!=Data.Hash(MultiSource+"/1.1/"+row.OriginalStateId) ||
                    !row.Candidates.OrderBy(c=>c.Id,StringComparer.Ordinal).SequenceEqual(labels) ||
                    row.Target.Count(t=>t==1)!=1 || !ids.Add(row.RecordId) || !families.Add(row.Family) || !states.Add(State(row)))
                    throw new InvalidDataException("Additional-language identity or split overlap.");
                extra.Add(row);
            }
            if (extra.Count!=128 || extra.GroupBy(r=>r.Language).Any(g=>g.Count()!=64 ||
                g.Count(r=>r.Candidates[Array.IndexOf(r.Target,1f)].Id=="reject")!=16))
                throw new InvalidDataException("Additional-language quotas differ.");
            held = held.Concat(extra).ToArray();
        }
        var sample = Data.Hash(string.Join("\n", held.Select(r => r.RecordId)));
        var order = Data.Hash(string.Join("\n", trained.Select(r => r.RecordId)));
        Console.WriteLine($"checked train={trained.Length},development={held.Length},sample={sample}");
        return (held, order, sample);
    }

    internal static void CheckLanguageTransfer(string root, RunBudget budget, string? additional = null)
        => TransferRows(root, "decision-20261215-r5", budget, additional);

    internal static void LanguageTransfer(string root, string baseModel, string gpu, string output, string saved,
        string savedSha, string trainerSha, RunBudget budget, string? additional = null)
    {
        var checkpoint = Data.Within(saved, "checkpoint.json");
        if (Directory.Exists(output) || File.Exists(output) || Data.FileHash(checkpoint, budget) != savedSha ||
            trainerSha.Length != 64 || !trainerSha.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Fresh destination, checkpoint digest and original trainer identity required.");
        var cp = Assets.Read(checkpoint, TrainerJson.Default.CheckpointReceipt);
        if (cp.SchemaVersion != 1 || cp.CorpusScheduleSha256 != null || cp.CompletedUpdates != MultiSteps ||
            cp.RunId is not ("decision-20261215-r5" or "decision-20261215-r6" or Hybrid17 or Hybrid43))
            throw new InvalidDataException("Expected a completed Unicode checkpoint.");
        var (held, order, sample) = TransferRows(root, cp.RunId, budget, additional);
        using var model = IndependentModelLoader.Load(baseModel, new() { Kernel = EncoderKernelMode.Scalar }, budget.Token);
        var inputs = new InputIdentity(Data.Hash(cp.RunId + "\n" + trainerSha + "\nbatch4-mean-1e-5-1e-3-wd0.01"),
            MassiveDigest, MassiveDigest, IndependentModelLoader.ConvertedEncoderSha256,
            IndependentModelLoader.TokenizerSha256, order, CudaFullEncoderTrainer.BackwardManifestSha256);
        if (cp.Inputs != inputs || cp.Config != model.Encoder.Config || model.EncoderSha256 != inputs.BaseEncoderSha256 ||
            model.TokenizerSha256 != inputs.TokenizerSha256 || model.Revision != IndependentModelLoader.SourceRevision)
            throw new InvalidDataException("Trainer, checkpoint, base, tokenizer, schedule or kernel identity differs.");

        const ulong memory = 10UL * 1024 * 1024 * 1024;
        // Restore requires a cursor strictly below MaximumUpdates. No training API is called here.
        var plan = new RunPlan(cp.RunId, root, MassiveDigest, baseModel, trainerSha[..40], MassiveDigest[..40],
            IndependentModelLoader.SourceRevision, cp.RunId==Hybrid43?43:17, MultiSteps + 1, OpenLimit, 128, 32,
            1e-5f, 1e-3f, 0.01f, memory, gpu, true);
        var evaluator = Data.FileHash(Environment.ProcessPath!, budget);
        using var process = Process.GetCurrentProcess();
        using var device = CudaDevice.Open(0);
        GpuAdmission.RequireDevice(device.Info, gpu);
        var baseline = device.GetMemorySnapshot();
        GpuAdmission.RequireMemory(baseline.FreeBytes, memory);
        OpenSetGroup[] groups;
        int longest = 0, forwards = 0;
        using (var trainer = new CudaFullEncoderTrainer(device, model.Encoder.Config, model.Encoder.Weights,
            maximumOwnedBytes: memory, cancellationToken: budget.Token))
        {
            Assets.Restore(saved, plan, inputs, trainer, budget);
            if (trainer.CompletedUpdates != MultiSteps || Data.FileHash(checkpoint, budget) != savedSha)
                throw new InvalidDataException("Changed checkpoint or incorrect restored cursor.");
            float[] Predict(TrainingRow row, bool rotate)
            {
                budget.Check();
                var (s, target) = Workflow.Sequence(model.Tokenizer, row, OpenLimit, rotate, budget, true);
                longest = Math.Max(longest, s.TokenIds.Length);
                forwards++;
                return trainer.Evaluate(s.TokenIds, s.MarkerPositions, row.Type, target, budget.Token).Probabilities;
            }
            groups = OpenSetMetrics.EvaluateProbabilities(held, Predict, budget);
            if (trainer.CompletedUpdates != MultiSteps || forwards != 2 * held.Length || groups.Length != (additional==null?3:5))
                throw new InvalidDataException("Zero-shot transfer cursor or denominator differs.");
        }
        Reclaimed(device, baseline);
        var result = new LanguageTransferReport("language-transfer", cp.RunId, inputs, gpu, process.Id,
            process.StartTime.ToUniversalTime(), trainerSha, evaluator, savedSha, cp.WeightsSha256, cp.CompletedUpdates,
            0, "json-unicode-v1", IntentDigest, ReasoningDigest, PanelsDigest, sample, held.Length,
            forwards, longest, groups, false, false)
            {AdditionalLanguagesSha256=additional==null?null:AdditionalDigest};
        Directory.CreateDirectory(output);
        var file = Data.Within(output, "result.json");
        Data.WriteNew(file, result, LanguageTransferJson.Default.LanguageTransferReport);
        Console.WriteLine(JsonSerializer.Serialize(result, LanguageTransferJson.Default.LanguageTransferReport));
        Console.WriteLine("report_sha256=" + Data.FileHash(file, budget));
    }
}
