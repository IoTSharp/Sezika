using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record TrialStep(long Step, int Expanded, int Tokens, int Longest, double Loss,
    double ReverseSeconds, double AdamSeconds, long Groups, long Replays, long LayerWaits,
    HeadUpdateCounts Heads, string InputSha256, string? CursorSha256, double? GradientNorm);
internal sealed record TrialReport(string Mode, int Process, string SourcePlan, string Binary, InputIdentity Inputs,
    string Gpu, int Driver, ulong PeakBytes, int Sources, int RawRows, int Expanded, long Tokens, int EosPadding,
    TrialStep[] Steps, string? CheckpointSha256, string? MidStateSha256, string FinalStateSha256,
    string? FinalScheduleSha256, bool BitwiseResume, bool FormalTrainingAdmitted, bool QualityAccepted)
{
    public int ExecutedRows => Steps.Length * CorpusBatch.Size;
    public int ExecutedExamples => Steps.Sum(x => x.Expanded);
    public long ExecutedTokens => Steps.Sum(x => (long)x.Tokens);
    public string EncodedPrefixSha256 { get; init; } = "";
    public long StagedMomentBytes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CacheEstimate[]? CacheEstimates { get; init; }
}

[JsonSerializable(typeof(TrialReport))]
internal partial class TrialJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // Immutable v5 data and recipe. This is a separate diagnostic identity with
    // no authority to publish, to resume production, or to extend an epoch.
    private const string SourcePlan = "5825ac4360207ff5eb7a21211e6dfeee5b19942b55acede72a63721d72719913";
    private const string PrefixCursor = "54a3235e63cd38f0b3cb0f053ff99f61cfb608c463148ca5c7396394b2fbda79";
    private const string PrefixEncoding = "290442b79b7f7632a7820a0694f2e85c4652306051dbfb906af3ffdcc6ff4580";

    internal static int EncoderTrial(string[] args)
    {
        if (args.Length is not (9 or 11) || args[1] is not ("inputs" or "baseline" or "packed" or "serial" or
            "compact" or "resume" or "serial-resume" or "long1" or "long2" or "cache-plan" or "compare" or
            "cache192" or "cache256" or "cache192-resume" or "cache256-resume" or "ordered192" or "ordered192-resume") ||
            !int.TryParse(args[7], out var steps) || steps is < 1 or > 64 || args[4].Length != 32 ||
            !args[4].All(char.IsAsciiHexDigit))
            throw new ArgumentException("encoder-trial inputs|baseline|packed|serial|compact|resume|serial-resume|long1|long2|cache-plan|compare|cache192|cache256|cache192-resume|cache256-resume|ordered192|ordered192-resume plan corpus gpu-uuid model fresh-output steps cancel [reference-output result-sha]");
        string mode = args[1];
        if (mode == "compare" && steps is not (2 or 9))
            throw new ArgumentException("Compare uses one warm-up and either one or eight measured updates.");
        string arm = mode switch
        {
            "resume" => "packed", "serial-resume" => "serial",
            "cache192-resume" => "cache192", "cache256-resume" => "cache256",
            "ordered192-resume" => "ordered192", _ => mode
        };
        bool restoring = arm != mode;
        if (restoring != (args.Length == 11)) throw new ArgumentException("Only resume requires a reference output and SHA.");
        int shortRows = arm switch { "cache192" or "ordered192" => 192, "cache256" => 256, _ => 0 };
        bool serial = arm is "serial" or "cache192" or "cache256";
        bool ordered = arm == "ordered192";
        bool split = arm == "packed" || serial || ordered;
        bool profile = mode is "long1" or "long2";
        bool baseline = mode == "baseline";
        if (profile && steps != 3 || restoring && steps < 2 || split && steps > 1 && steps % 2 != 0)
            throw new ArgumentException("Use three profile passes or an even number of updates for a split trial.");
        using var budget = new RunBudget(720, args[8]);
        if (Path.Exists(args[6])) throw new IOException("New trial directory required.");
        using var planLock = File.OpenRead(args[2]);
        if (Data.FileHash(args[2], budget) != SourcePlan) throw new InvalidDataException("Expected the original v5 plan.");
        var original = Assets.Read(args[2], CorpusWorkflowJson.Default.CorpusRunPlan);
        if (!original.ExperimentalOnly || original is not { SchemaVersion: 5, Schedule: BatchSchedule, SequenceEncoding: "json-unicode-v1" })
            throw new InvalidDataException("Private v5 inputs only.");
        var binary = Data.Hash(string.Join("\n", new[] { "Sezika.CleanDevelopment.dll", "Sezika.Cuda.dll", "Sezika.dll" }
            .Select(name => Data.FileHash(Path.Combine(AppContext.BaseDirectory, name), budget))));
        int chunk = mode == "long2" ? 2 : mode == "long1" ? 1 : 0;
        const ulong cap = 6000UL * 1024 * 1024;
        var trial = baseline ? null : new EncoderExperiment(GroupSize: serial ? 1 : 8,
            ExtraActivationBytes: profile ? 0UL : 256UL << 20, GlobalHeadChunk: chunk,
            TrimLongWorkspace: mode == "compact", StageMomentsFrom: profile ? 4096 : 0,
            ShortCacheRows: shortRows, OrderedGroups: ordered);
        var p = original with
        {
            RunId = "private-encoder-trial-" + arm,
            CorpusRoot = Path.GetFullPath(args[3]), BaseModelRoot = Path.GetFullPath(args[5]),
            LengthReportPath = Data.Within(args[3], "lengths.json"), ExpectedGpuUuid = args[4],
            MaximumOwnedBytes = cap, TrainerSha256 = binary
        };
        var corpus = new Corpus(p.CorpusRoot, p.CorpusManifestSha256, p.CorpusBindingsSha256, budget);
        var lengths = Lengths(p, corpus, budget);
        var policy = TrainingPolicy(corpus, lengths, budget);
        Console.WriteLine($"Private v5 trial={mode} steps={steps} tool={binary} original_plan={SourcePlan}");
        using var package = IndependentModelLoader.Load(p.BaseModelRoot, budget.Token);
        if (package.TokenizerSha256 != lengths.TokenizerSha256 || package.Encoder.Config.MaxTokens != p.MaximumTokens)
            throw new InvalidDataException("Unexpected base or tokenizer.");
        var output = Directory.CreateDirectory(args[6]).FullName;
        var batches = new EncodedBatch[steps];
        var snapshots = new CorpusScheduleCursor[steps];
        var hashes = new string[steps];
        var sources = new HashSet<string>(StringComparer.Ordinal);
        var heads = new HeadUpdateCounts();
        int snli = 0, expanded = 0, padding = 0;
        long tokens = 0;
        using (var stream = new CorpusSchedule(corpus, p, 0, null, budget, lengths.TrainingBySource))
        {
            var first = ReadBatch(stream, p, 0, budget);
            for (int i = 0; i < steps; i++)
            {
                budget.Check();
                var rows = i == 0 || profile ? (TrainingRow[])first.Clone() : ReadBatch(stream, p, i, budget);
                if (profile && i == 2)
                {
                    var longest = corpus.Rows(budget, lengths.LongestTrainingSource, "train")
                        .First(item => !item.Excluded && item.Row.RecordId == lengths.LongestTrainingRecordId);
                    rows[0] = longest.Row;
                    padding = p.MaximumTokens - lengths.LongestTrainingTokens;
                }
                for (int slot = 0; slot < rows.Length; slot++)
                {
                    var row = rows[slot];
                    if (!profile && 8*i + slot < 17 && sources.Contains(row.Source!.Dataset))
                        throw new InvalidDataException("Opening source cycle changed.");
                    sources.Add(row.Source!.Dataset);
                    if (row.Source.Dataset == CorpusBatch.SnliSource) snli++;
                }
                var batch = EncodeBatch(rows, p, profile ? 0 : RecordsAt(p,i), policy, lengths, package.Tokenizer,
                    profile && i == 2 ? p.MaximumTokens : 0, budget);
                batches[i] = batch;
                hashes[i] = BatchDigest(batch, budget);
                expanded += batch.Examples.Length;
                tokens += batch.Examples.Sum(e => e.Ids.Length);
                heads = new(heads.Choice + Has(MarkerQuestionType.Choice), heads.Boolean + Has(MarkerQuestionType.Boolean),
                    heads.Score + Has(MarkerQuestionType.Score));
                int Has(MarkerQuestionType type) => batch.Examples.Any(e => e.Type == type) ? 1 : 0;
                snapshots[i] = stream.Snapshot() with { Heads = heads };
                if (!profile) CorpusSchedule.Validate(snapshots[i], (i+1)*8, p);
                if (i == 0 || (i+1)%8 == 0 || i+1 == steps)
                    Console.WriteLine($"input batches={i+1}/{steps} sources={sources.Count} expanded={expanded} tokens={tokens}");
            }
        }
        int raw = steps * CorpusBatch.Size;
        if (expanded != raw + 5*snli || !profile && sources.Count != Math.Min(raw,17))
            throw new InvalidDataException("Source coverage or expansion mismatch.");
        var finalSchedule = profile ? null : CorpusSchedule.Hash(snapshots[^1]);
        if (steps == 64 && (finalSchedule != PrefixCursor || tokens != 86029 || expanded != 602))
            throw new InvalidDataException("Frozen 512-row launch receipt differs.");
        var digest = Data.Hash(string.Join("\n", hashes));
        if (steps == 64 && (mode == "cache-plan" || shortRows > 0) && digest != PrefixEncoding)
            throw new InvalidDataException("Cache study prefix differs from the serial reference.");
        string binding = Data.Hash(FormattableString.Invariant($"v1|{SourcePlan}|{p.RunId}|{binary}|{p.ExpectedGpuUuid}|{cap}|{steps}|{chunk}|{digest}"));
        var inputs = Identity(p, binding, corpus, package.EncoderSha256, package.TokenizerSha256) with
        {
            BackwardManifestSha256 = baseline ? CudaFullEncoderTrainer.BackwardManifestSha256 : EncoderExperiment.Manifest
        };
        Console.WriteLine($"input_sha={digest} schedule={finalSchedule} heads={heads} padding={padding} snli={snli}");
        var reports = new List<TrialStep>();
        string? checkpointSha = null, midState = null;
        string finalState = "";
        var storage = StoragePlan(p);
        int start = 0;
        TrialReport? expected = null;
        if (restoring)
        {
            var path = Data.Within(args[9], "result.json");
            using var fileLock = File.OpenRead(path);
            if (Data.FileHash(path, budget) != args[10]) throw new InvalidDataException("Trial receipt SHA differs.");
            expected = Assets.Read(path, TrialJson.Default.TrialReport);
            if (expected.Mode != arm || expected.Binary != binary || expected.EncodedPrefixSha256 != digest ||
                expected.Inputs != inputs || expected.Process == Environment.ProcessId ||
                expected.CheckpointSha256 is not {Length:64} || expected.Steps.Length != steps ||
                expected.FinalScheduleSha256 != finalSchedule || expected.MidStateSha256 is not {Length:64})
                throw new InvalidDataException("Independent trial identity or schedule differs.");
            start = steps / 2;
            checkpointSha = expected.CheckpointSha256;
        }

        ulong peak = 0;
        long stagedBytes = 0;
        int driver = 0;
        CacheEstimate[]? estimates = null;
        if (mode == "cache-plan")
            estimates = EstimateCache(package.Encoder.Config, batches, cap, budget);
        else if (mode != "inputs")
        {
            using var gpu = CudaDevice.Open(0);
            ulong free = gpu.GetMemorySnapshot().FreeBytes;
            Console.WriteLine($"preflight device={gpu.Info.Uuid} free={free} limit={cap}");
            if (gpu.Info.Uuid != p.ExpectedGpuUuid || gpu.ProfilingEnabled || free < cap + (384UL << 20))
                throw new InvalidOperationException("Trial device differs or has insufficient free memory.");
            driver = gpu.Info.DriverVersion;
            Console.WriteLine($"device={gpu.Info.Name} uuid={gpu.Info.Uuid} driver={driver} limit={cap}");
            if (mode == "compare")
                return CompareOrdered(gpu, package, p, batches, inputs, digest, output, budget);
            using (var trainer = new CudaFullEncoderTrainer(gpu,package.Encoder.Config,package.Encoder.Weights,null,
                cap,budget.Token,true,baseline ? 1 : 4,trial))
            {
                if (expected != null)
                {
                    if (expected.Driver != driver) throw new InvalidDataException("Driver identity differs.");
                    var saved = RestoreTrial(Data.Within(args[9],"checkpoint"),checkpointSha!,p,storage,inputs,trainer,budget);
                    if (trainer.CompletedUpdates != start || CorpusSchedule.Hash(saved) != CorpusSchedule.Hash(snapshots[start-1]))
                        throw new InvalidDataException("Fresh schedule replay disagrees with the stored cursor.");
                    midState = TrialStateSha(trainer,budget);
                    if (midState != expected.MidStateSha256) throw new InvalidDataException("Restored optimizer state differs.");
                    using var resumed = new CorpusSchedule(corpus,p,saved.Completed,saved,budget,lengths.TrainingBySource);
                    for (int i = start; i < steps; i++)
                    {
                        budget.Check();
                        var rows = ReadBatch(resumed,p,i,budget);
                        var batch = EncodeBatch(rows,p,RecordsAt(p,i),policy,lengths,package.Tokenizer,0,budget);
                        var position = resumed.Snapshot() with { Heads = snapshots[i].Heads };
                        if (BatchDigest(batch,budget) != hashes[i] || CorpusSchedule.Hash(position) != CorpusSchedule.Hash(snapshots[i]))
                            throw new InvalidDataException("Resumed physical order or encoded inputs differ.");
                        batches[i] = batch;
                    }
                }
                for (int i = start; i < steps; i++)
                {
                    budget.Check();
                    var batch = batches[i];
                    long groups = trainer.PhysicalGroups, replays = trainer.ReplayedLayers, waits = trainer.LayerSynchronizationCount;
                    long time = Stopwatch.GetTimestamp();
                    // Group completion cannot be attributed to a single source.
                    var result = ordered
                        ? trainer.BackwardWeightedBatch(batch.Examples, batch.Weights, 600, budget.Token)
                        : BackwardBatch(batch,trainer,null,budget);
                    double reverse = Stopwatch.GetElapsedTime(time).TotalSeconds;
                    if (result.BackwardManifestSha256 != inputs.BackwardManifestSha256 || !double.IsFinite(result.Loss))
                        throw new InvalidDataException("Backward identity or loss differs.");
                    double norm = 0;
                    if (i > 0 && (i == 1 || i+1 == steps))
                    {
                        var gradient = trainer.ReadParameter("model.layers.0.attn.Wqkv.weight",true);
                        for (int j = 0; j < gradient.Length; j++)
                        {
                            if ((j & 32767) == 0) budget.Check();
                            norm += (double)gradient[j] * gradient[j];
                        }
                        norm = Math.Sqrt(norm);
                        if (!double.IsFinite(norm) || norm == 0) throw new ArithmeticException("Missing encoder gradient.");
                    }
                    time = Stopwatch.GetTimestamp();
                    trainer.ApplyActiveAdamW(p.EncoderRate,p.HeadRate,p.WeightDecay,budget.Token);
                    double optimizer = Stopwatch.GetElapsedTime(time).TotalSeconds;
                    if (trainer.CompletedUpdates != i+1 || trainer.CompletedHeadUpdates != snapshots[i].Heads)
                        throw new InvalidDataException("Active AdamW clocks differ from input projection.");
                    var step = new TrialStep(i+1,batch.Examples.Length,result.TokenCount,batch.Examples.Max(e=>e.Ids.Length),
                        result.Loss,reverse,optimizer,baseline ? batch.Examples.Length : trainer.PhysicalGroups-groups,
                        trainer.ReplayedLayers-replays,trainer.LayerSynchronizationCount-waits,trainer.CompletedHeadUpdates,
                        hashes[i],profile ? null : CorpusSchedule.Hash(snapshots[i]),norm > 0 ? norm : null);
                    reports.Add(step);
                    Console.WriteLine($"step={step.Step} n={step.Expanded} tokens={step.Tokens} longest={step.Longest} loss={step.Loss:R} reverse_s={reverse:F4} adam_s={optimizer:F4} groups={step.Groups} replays={step.Replays} norm={step.GradientNorm:G7}");
                    if (expected != null)
                    {
                        var previous = expected.Steps[i];
                        // Workspace capacity depends on earlier input lengths. It is not
                        // AdamW state. Preserve both replay counts in the two receipts.
                        if (step.Replays != previous.Replays)
                            Console.WriteLine($"cache step={step.Step} continuous={previous.Replays} resumed={step.Replays}");
                        if (step != (previous with { ReverseSeconds = reverse, AdamSeconds = optimizer, Replays = step.Replays }))
                            throw new InvalidDataException("Independent continuation step differs.");
                    }
                    if (split && !restoring && i+1 == steps/2)
                    {
                        midState = TrialStateSha(trainer,budget);
                        checkpointSha = SaveTrial(output,storage,inputs,trainer,snapshots[i],budget);
                        Console.WriteLine($"saved step={trainer.CompletedUpdates} sha={checkpointSha} state={midState}");
                    }
                }
                stagedBytes = trainer.StagedMomentBytes;
                if (profile)
                {
                    if (trainer.StagedMomentBytes != 8L * package.Encoder.Config.VocabularySize * package.Encoder.Config.HiddenSize ||
                        reports[^1].Longest != p.MaximumTokens || !batches[^1].Padded)
                        throw new InvalidOperationException("The longest gradient did not run with staged optimizer state.");
                    Console.WriteLine($"profile head_chunk={chunk} staged_moment_bytes={trainer.StagedMomentBytes}");
                }
                finalState = TrialStateSha(trainer,budget);
                if (expected != null && finalState != expected.FinalStateSha256)
                    throw new InvalidDataException("Independent continuation state differs.");
            }
            var memory = gpu.GetMemorySnapshot();
            peak = memory.PeakOwnedBytes;
            if (peak > cap || memory.OwnedBytes != 0 || memory.LoadedModuleCount != 0 || memory.ReleaseFailureCount != 0)
                throw new InvalidOperationException("Trial resource budget or cleanup failed.");
        }
        var report = new TrialReport(mode,Environment.ProcessId,SourcePlan,binary,inputs,p.ExpectedGpuUuid,driver,peak,
            sources.Count,raw,expanded,tokens,padding,reports.ToArray(),checkpointSha,midState,finalState,finalSchedule,
            expected != null,false,false) { EncodedPrefixSha256 = digest, StagedMomentBytes = stagedBytes, CacheEstimates = estimates };
        var resultPath = Data.Within(output,"result.json");
        budget.Check();
        Data.WriteNew(resultPath,report,TrialJson.Default.TrialReport);
        Console.WriteLine($"trial={mode} final_state={finalState} peak={peak} resume={expected != null} report_sha={Data.FileHash(resultPath,budget)}");
        return 0;
    }

    private static string BatchDigest(EncodedBatch batch, RunBudget budget)
    {
        var data = new StringBuilder();
        foreach (var example in batch.Examples)
        {
            budget.Check();
            data.Append((int)example.Type).Append('/').Append(Data.Hash(MemoryMarshal.AsBytes(example.Ids.AsSpan())))
                .Append('/').Append(Data.Hash(MemoryMarshal.AsBytes(example.Markers.AsSpan())))
                .Append('/').Append(Data.Hash(MemoryMarshal.AsBytes(example.Target.AsSpan()))).Append('\n');
        }
        data.Append(Data.Hash(MemoryMarshal.AsBytes(batch.Weights.AsSpan())));
        return Data.Hash(data.ToString());
    }
}
