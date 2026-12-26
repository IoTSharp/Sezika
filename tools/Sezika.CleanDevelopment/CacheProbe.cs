using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

// Separate process for an ordered-v5 experiment. The source series is read-only.
// A resume consumes only the single, separately bound diagnostic checkpoint.
internal static partial class CorpusWorkflow
{
    private sealed record CacheBatch(EncodedBatch Batch, string Digest, CorpusScheduleCursor? Cursor,
        HeadUpdateCounts Heads, double InputSeconds);

    private static EncoderExperiment CacheSettings(string arm) => arm switch
    {
        "256x192" => OrderedSettings(),
        "512x192" => OrderedSettings() with { ExtraActivationBytes = 512UL << 20 },
        "768x192" => OrderedSettings() with { ExtraActivationBytes = 768UL << 20 },
        "768x256" => OrderedSettings() with { ExtraActivationBytes = 768UL << 20, ShortCacheRows = 256 },
        "768x256-adaptive" => CacheSettings("768x256") with { AdaptiveActivations = true },
        _ => throw new ArgumentException("Expected 256x192, 512x192, 768x192, 768x256 or 768x256-adaptive.")
    };

    // Only the saved midpoint must be resumable. The last comparison step
    // may consume the last batch, including in the original 64-step probe.
    private static bool HasCacheWindow(long saved, long total, int checkpointEvery, int? interval)
    {
        if (saved < 0 || saved >= total) return false;
        if (interval is null) return total - saved >= 64;
        return interval is 1 or 1024 && checkpointEvery == 1024 &&
            saved % checkpointEvery == 0 && total - saved > interval.Value;
    }

    internal static void CheckCacheProbe()
    {
        var ordered = CacheSettings("256x192");
        var fixedSlots = CacheSettings("768x256");
        if (ordered != new EncoderExperiment(ShortCacheRows: 192, OrderedGroups: true) ||
            fixedSlots != (ordered with { ExtraActivationBytes = 768UL << 20, ShortCacheRows = 256 }) ||
            CacheSettings("768x256-adaptive") != (fixedSlots with { AdaptiveActivations = true }) ||
            !HasCacheWindow(1024, 1088, 1024, null) || HasCacheWindow(1024, 1087, 1024, null) ||
            !HasCacheWindow(1024, 1026, 1024, 1) || HasCacheWindow(1024, 1025, 1024, 1) ||
            !HasCacheWindow(1024, 2049, 1024, 1024) || HasCacheWindow(1024, 2048, 1024, 1024) ||
            HasCacheWindow(1023, 2049, 1024, 1024) || HasCacheWindow(1024, 2049, 512, 1024) ||
            !HasCacheWindow(622592, 1824090, 1024, 1024))
            throw new InvalidDataException("Cache probe settings or completion boundary changed.");
        Console.WriteLine("PASS cache probe settings, exact tail, interval alignment and follow-up step.");
    }

    internal static int CacheProbe(string[] args)
    {
        if (args.Length < 9 || args.Length != (args[1] switch
            { "tiny" or "shape" or "transition" or "window" => 9, "split" => 10, "resume" => 12,
                "interval" => 13, "reload" => 15, _ => -1 }))
            throw new ArgumentException("cache-probe tiny|shape|transition|window|split|resume|interval|reload series plan-sha profile-sha source-checkpoint cursor-sha cancel arms [scratch [interval-steps code-commit manifest-sha] [checkpoint-sha state-sha]]");
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        string mode = args[1];
        bool shape = mode is "tiny" or "shape" or "transition";
        bool period = mode is "interval" or "reload";
        bool restoring = mode is "resume" or "reload";
        bool divided = period || mode is "split" or "resume";
        int checkpointStep = !period ? 32 : args[10] switch
        {
            "1" => 1, "1024" => 1024, _ => throw new ArgumentException("Expected tiny or one 1024-step interval.")
        };
        if (period && (args[11].Length != 40 || !args[11].All(char.IsAsciiHexDigitLower) ||
            args[12].Length != 64 || !args[12].All(char.IsAsciiHexDigitLower)))
            throw new ArgumentException("Expected the build source commit and engineering manifest SHA.");
        string[] arms = args[8].Split(',', 5);
        if (arms.Length > 4 || arms.Distinct(StringComparer.Ordinal).Count() != arms.Length ||
            (divided || mode == "tiny") && arms.Length != 1)
            throw new ArgumentException("One to four unique arms, one for a tiny or divided trial.");
        var settings = arms.Select(CacheSettings).ToArray();
        using var budget = new RunBudget(mode switch
            { "tiny" => 180, "shape" or "transition" => 420, "interval" when checkpointStep == 1024 => 1260, _ => 720 }, args[7]);
        string series = Path.GetFullPath(args[2]);
        string At(string name) => Data.Within(series, name);
        string source = Path.GetFullPath(args[5]);
        string cursor = Data.Within(source, "corpus-cursor.json");
        string profilePath = At("profile/profile.json");
        string? scratch = null;
        if (divided)
        {
            scratch = Path.GetFullPath(args[9]);
            if (!OperatingSystem.IsLinux() || Path.GetDirectoryName(scratch) != "/dev/shm" ||
                !Path.GetFileName(scratch).StartsWith("sezika-cache-", StringComparison.Ordinal) ||
                !Directory.Exists(scratch) || new DirectoryInfo(scratch).LinkTarget is not null ||
                !restoring && Path.Exists(Data.Within(scratch, "checkpoint")))
                throw new IOException("Dedicated memory-disk scratch required.");
        }
        if (!source.StartsWith(At("full") + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Data.FileHash(At("plan.json"), budget) != args[3] || Data.FileHash(profilePath, budget) != args[4] ||
            Data.FileHash(cursor, budget) != args[6] || !File.Exists(At("profile/resources-reclaimed.txt")))
            throw new InvalidDataException("Source plan, profile or cursor differs.");
        var plan = Assets.Read(At("plan.json"), CorpusWorkflowJson.Default.CorpusRunPlan);
        _ = Algorithm(plan);
        if (plan is not { SchemaVersion: 5, ExecutionMode: OrderedFp32Mode, ExperimentalOnly: true,
            Epochs: 1, Seed: 17, MaximumTokens: 8192, TrainRecords: 14_592_720 } ||
            plan.MaximumOwnedBytes != 14UL << 30 || Data.FileHash(At("Trainer"), budget) != plan.TrainerSha256 ||
            Data.FileHash(At("source-manifest.json"), budget) != plan.SourceManifestSha256)
            throw new InvalidDataException("Unexpected ordered v5 training assets.");

        var corpus = new Corpus(plan.CorpusRoot, plan.CorpusManifestSha256, plan.CorpusBindingsSha256, budget);
        var lengths = Lengths(plan, corpus, budget);
        var policy = TrainingPolicy(corpus, lengths, budget);
        using var model = IndependentModelLoader.Load(plan.BaseModelRoot, new() { Kernel = EncoderKernelMode.Scalar }, budget.Token);
        var inputs = Identity(plan, args[3], corpus, model.EncoderSha256, model.TokenizerSha256);
        var profile = Assets.Read(profilePath, CorpusWorkflowJson.Default.CorpusProfileReceipt);
        if (profile is not { Status: "PASS_real_base_corpus_profile_only", BatchSize: CorpusBatch.Size,
            OrderedTailProbe: true, MaximumTokensTested: 8192 } || profile.RunId != plan.RunId ||
            profile.GpuUuid != plan.ExpectedGpuUuid || profile.Inputs != inputs || lengths.TokenizerSha256 != model.TokenizerSha256)
            throw new InvalidDataException("Incompatible training profile.");
        long saved = Resume(source, plan, inputs, budget);
        var origin = Assets.Read(cursor, CorpusWorkflowJson.Default.CorpusCursorReceipt).Schedule;
        if (origin?.Heads is null ||
            !HasCacheWindow(saved, GlobalUpdates(plan), plan.CheckpointEvery, period ? checkpointStep : null))
            throw new InvalidDataException("Incomplete v5 optimizer or insufficient records.");
        if (mode is "shape" or "transition")
        {
            for (int i = 0; i < corpus.Manifest.Shards.Length; i++)
            {
                budget.Check();
                corpus.VerifyShard(i, budget);
                if ((i + 1) % 50 == 0 || i + 1 == corpus.Manifest.Shards.Length)
                    Console.WriteLine($"verified_shards={i+1}/{corpus.Manifest.Shards.Length}");
            }
        }

        using var self = Process.GetCurrentProcess();
        string binary = Data.FileHash(Environment.ProcessPath!, budget);
        Console.WriteLine($"probe={mode} pid={self.Id} start={self.StartTime.ToUniversalTime():O} binary={binary} parent_step={saved} plan={args[3]} cursor={args[6]}");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromMilliseconds(1500), MaxResponseContentBufferSize = 16384 };
        void CheckService()
        {
            budget.Check();
            long time = Stopwatch.GetTimestamp();
            var bytes = http.GetByteArrayAsync("http://127.0.0.1:5237/health", budget.Token).GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(bytes);
            double ms = Stopwatch.GetElapsedTime(time).TotalMilliseconds;
            if (doc.RootElement.GetProperty("status").GetString() != "ok" ||
                !doc.RootElement.GetProperty("device").GetProperty("online").GetBoolean() || ms >= 1500)
                throw new InvalidOperationException("Co-resident service is unhealthy.");
            Console.WriteLine($"health_ms={ms:F3}");
        }
        CheckService();
        using var gpu = Device(plan);
        GpuAdmission.RequireProfile(profilePath, plan, profile, gpu.Info, budget);
        Console.WriteLine($"device={gpu.Info.Uuid} driver={gpu.Info.DriverVersion} cap={plan.MaximumOwnedBytes} manifest={inputs.BackwardManifestSha256}");
        int count = mode switch { "tiny" or "reload" => 1, "shape" => 4, "transition" => 12, "window" => 64,
            "interval" => checkpointStep + 1, _ => 32 };
        var offset = shape ? 0 : saved;
        var position = shape ? null : origin;
        // Bind the temporary optimizer state to this binary and this exact arm,
        // separately from the immutable inputs of the parent series.
        var trial = plan with { RunId = "private-cache-" + arms[0], TrainerSha256 = binary };
        string trialSha = Data.Hash(string.Join("\n", "cache-probe-v1", args[3], args[4], args[6], binary, arms[0]));
        if (period)
        {
            // Bind the isolated save to an actual, independently readable plan.
            // The diagnostic executable cannot dispatch train-corpus.
            trial = trial with { RunId = $"cache-{arms[0]}-{checkpointStep}-{trialSha[..24]}",
                SourceCommit = args[11], SourceManifestSha256 = args[12] };
            string file = Data.Within(scratch!, "plan.json");
            if (!restoring) Data.WriteNew(file, trial, CorpusWorkflowJson.Default.CorpusRunPlan);
            if (Assets.Read(file, CorpusWorkflowJson.Default.CorpusRunPlan) != trial)
                throw new InvalidDataException("Unexpected cache interval plan.");
            trialSha = Data.FileHash(file, budget);
            Console.WriteLine($"interval_plan={trialSha} interval_steps={checkpointStep} source_commit={args[11]} snapshot={args[12]}");
        }
        var trialInputs = inputs with { PlanSha256 = trialSha };
        if (restoring)
        {
            string middle = Data.Within(scratch!, "checkpoint");
            if (Data.FileHash(Data.Within(middle, "checkpoint.json"), budget) != args[^2] ||
                Resume(middle, trial, trialInputs, budget) != saved + checkpointStep)
                throw new InvalidDataException("Unexpected midpoint.");
            position = Assets.Read(Data.Within(middle, "corpus-cursor.json"), CorpusWorkflowJson.Default.CorpusCursorReceipt).Schedule;
            offset = saved + checkpointStep;
        }
        // Short comparisons share pre-encoded batches. A full interval reads each
        // batch immediately before use so input work is inside its wall clock.
        var sequence = CacheInputs(plan, corpus, lengths, policy, model.Tokenizer, offset, position, count, budget);
        var batches = period ? null : sequence.ToArray();
        if (batches is not null)
            Console.WriteLine($"input={Data.Hash(string.Join("\n", batches.Select(x => x.Digest)))} encode_s={batches.Sum(x => x.InputSeconds):F6} start_update={offset} batches={count}");
        var reference = new long[count];
        string? referenceState = null, referenceGradient = null;
        for (int arm = 0; arm < arms.Length; arm++)
        {
            CheckService();
            gpu.ResetTelemetry();
            var initial = gpu.GetMemorySnapshot();
            GpuAdmission.RequireMemory(initial.FreeBytes, plan.MaximumOwnedBytes);
            string name = arms[arm];
            Console.WriteLine($"arm={name} pre_free={initial.FreeBytes} rows={settings[arm].ShortCacheRows} group_size={settings[arm].GroupSize} extra={settings[arm].ExtraActivationBytes} adaptive={settings[arm].AdaptiveActivations}");
            long armStart = Stopwatch.GetTimestamp();
            using (var trainer = new CudaFullEncoderTrainer(gpu, model.Encoder.Config, model.Encoder.Weights,
                null, plan.MaximumOwnedBytes, budget.Token, true, 4, settings[arm]))
            {
                if (!shape)
                {
                    long started = Stopwatch.GetTimestamp();
                    if (restoring)
                    {
                        var restored = RestoreTrial(Data.Within(scratch!, "checkpoint"), args[^2], trial,
                            StoragePlan(trial), trialInputs, trainer, budget);
                        if (CorpusSchedule.Hash(restored) != CorpusSchedule.Hash(position!) || TrialStateSha(trainer, budget) != args[^1])
                            throw new InvalidDataException("Restored state does not match the independent midpoint.");
                    }
                    else Assets.Restore(source, StoragePlan(plan), inputs, trainer, budget, origin.Heads);
                    if (trainer.CompletedUpdates != offset || trainer.CompletedHeadUpdates != position!.Heads)
                        throw new InvalidDataException("Optimizer restore failed.");
                    Console.WriteLine($"restored_step={offset} restore_s={Stopwatch.GetElapsedTime(started).TotalSeconds:F6}");
                }
                double reverse = 0, adam = 0;
                ulong minFree = initial.FreeBytes;
                using var stream = (batches ?? sequence).GetEnumerator();
                var digests = new string[count];
                double encode = 0;
                long tokens = 0;
                CorpusScheduleCursor? last = null;
                long windowStart = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++)
                {
                    if (i % 8 == 0) CheckService();
                    budget.Check();
                    if (!stream.MoveNext()) throw new InvalidDataException("Short cache input sequence.");
                    var item = stream.Current;
                    last = item.Cursor;
                    digests[i] = item.Digest;
                    encode += item.InputSeconds;
                    long groups = trainer.PhysicalGroups, replays = trainer.ReplayedLayers;
                    long start = Stopwatch.GetTimestamp();
                    var result = trainer.BackwardWeightedBatch(item.Batch.Examples, item.Batch.Weights, 120, budget.Token);
                    double backward = Stopwatch.GetElapsedTime(start).TotalSeconds;
                    tokens += result.TokenCount;
                    if (arm == 0) reference[i] = BitConverter.DoubleToInt64Bits(result.Loss);
                    if (!double.IsFinite(result.Loss) || reference[i] != BitConverter.DoubleToInt64Bits(result.Loss) ||
                        result.BackwardManifestSha256 != inputs.BackwardManifestSha256 ||
                        result.TokenCount != item.Batch.Examples.Sum(e => e.Ids.Length) ||
                        trainer.PackedLossReadbacks != i + 1 || result.CompletedUpdates != offset + i)
                        throw new InvalidDataException($"Loss, identity or batch accounting differs at {name} {i+1}.");
                    if (i == count - 1 && (count > 1 || restoring))
                    {
                        var gradient = trainer.ReadParameter("model.layers.0.attn.Wqkv.weight", true);
                        if (!gradient.All(float.IsFinite) || !gradient.Any(v => v != 0))
                            throw new ArithmeticException("Missing finite encoder gradient.");
                        var digest = Data.Hash(MemoryMarshal.AsBytes(gradient.AsSpan()));
                        referenceGradient ??= digest;
                        if (digest != referenceGradient) throw new InvalidDataException("Final QKV gradient differs.");
                        Console.WriteLine($"gradient={digest}");
                    }
                    start = Stopwatch.GetTimestamp();
                    trainer.ApplyActiveAdamW(plan.EncoderRate, plan.HeadRate, plan.WeightDecay, budget.Token);
                    double update = Stopwatch.GetElapsedTime(start).TotalSeconds;
                    reverse += backward;
                    adam += update;
                    var memory = gpu.GetMemorySnapshot();
                    minFree = Math.Min(minFree, memory.FreeBytes);
                    if (trainer.CompletedUpdates != offset+i+1 || trainer.CompletedHeadUpdates != item.Heads ||
                        memory.PeakOwnedBytes > plan.MaximumOwnedBytes || minFree < 1UL << 30)
                        throw new InvalidDataException("Optimizer, head clock or memory gate failed.");
                    long groupCount = trainer.PhysicalGroups - groups;
                    int longest = item.Batch.Examples.Max(x => x.Ids.Length);
                    if (shape && ((i == 2 && longest != plan.MaximumTokens) ||
                        (i == 3 && (longest >= plan.MaximumTokens || groupCount >= item.Batch.Examples.Length))))
                        throw new InvalidDataException("Missing longest shape or return to short groups.");
                    Console.WriteLine($"i={i+1} tok={result.TokenCount} max={longest} loss={result.Loss:R} b={backward:F6} a={update:F6} g={groupCount} r={trainer.ReplayedLayers-replays} frames={trainer.WorkspaceGeneration}");
                    if (mode == "interval" && i + 1 == checkpointStep)
                    {
                        CheckService();
                        long saveStart = Stopwatch.GetTimestamp();
                        string sha = SaveTrial(scratch!, StoragePlan(trial), trialInputs, trainer, last!, budget);
                        long savedAt = Stopwatch.GetTimestamp();
                        Console.WriteLine($"interval_end={trainer.CompletedUpdates} input={Data.Hash(string.Join("\n", digests[..checkpointStep]))} tokens={tokens} encode_s={encode:F6} backward_s={reverse:F6} adam_s={adam:F6} groups={trainer.PhysicalGroups} replays={trainer.ReplayedLayers} frames={trainer.WorkspaceGeneration} save_s={Stopwatch.GetElapsedTime(saveStart, savedAt).TotalSeconds:F6} window_s={Stopwatch.GetElapsedTime(windowStart, savedAt).TotalSeconds:F6} arm_s={Stopwatch.GetElapsedTime(armStart, savedAt).TotalSeconds:F6}");
                        Console.WriteLine($"midpoint={sha} state={TrialStateSha(trainer, budget)} schedule={CorpusSchedule.Hash(last!)}");
                        CheckService();
                    }
                }
                CheckService();
                string state = TrialStateSha(trainer, budget);
                referenceState ??= state;
                if (state != referenceState) throw new InvalidDataException("Final weights or moments differ.");
                if (period) Console.WriteLine($"follow_input={digests[^1]}");
                string schedule = last is null ? "none" : CorpusSchedule.Hash(last);
                if (mode == "split")
                {
                    long start = Stopwatch.GetTimestamp();
                    var sha = SaveTrial(scratch!, StoragePlan(trial), trialInputs, trainer, last!, budget);
                    Console.WriteLine($"midpoint={sha} save_s={Stopwatch.GetElapsedTime(start).TotalSeconds:F6}");
                }
                var heads = trainer.CompletedHeadUpdates;
                Console.WriteLine($"end={name} n={count} backward_s={reverse:F6} adam_s={adam:F6} groups={trainer.PhysicalGroups} replays={trainer.ReplayedLayers} waits={trainer.LayerSynchronizationCount} reads={trainer.PackedLossReadbacks} peak={gpu.GetMemorySnapshot().PeakOwnedBytes} min_free={minFree} heads={heads.Choice},{heads.Boolean},{heads.Score} schedule={schedule} state={state}");
            }
            Reclaimed(gpu, initial);
            CheckService();
            Console.WriteLine($"released={name} free={gpu.GetMemorySnapshot().FreeBytes}");
        }
        if (Data.FileHash(cursor, budget) != args[6] || Data.FileHash(At("plan.json"), budget) != args[3])
            throw new InvalidDataException("Source changed during replay.");
        Console.WriteLine("PASS_cache_probe formal_updates=0 quality=NOT_RUN");
        return 0;
    }

    private static IEnumerable<CacheBatch> CacheInputs(CorpusRunPlan plan, Corpus corpus, CorpusLengthReceipt lengths,
        CorpusSourcePolicy policy, TokenizerJson tokenizer, long offset, CorpusScheduleCursor? position,
        int count, RunBudget budget)
    {
        bool shape = position is null;
        if (shape ? count is not (1 or 4 or 12) || offset != 0 : count is not (1 or 2 or 32 or 64 or 1025) || position?.Heads is null)
            throw new InvalidDataException("Unexpected cache window or missing resume schedule.");
        using var stream = new CorpusSchedule(corpus, plan, RecordsAt(plan, offset), position, budget, lengths.TrainingBySource);
        var heads = position?.Heads ?? new HeadUpdateCounts();
        TrainingRow[]? first = null;
        for (int i = 0; i < count; i++)
        {
            budget.Check();
            long start = Stopwatch.GetTimestamp();
            long step = shape ? Math.Max(0, i - 3) : offset + i;
            var rows = shape && i < 4 ? first ??= ReadBatch(stream, plan, 0, budget) : ReadBatch(stream, plan, step, budget);
            if (shape && i == 2)
            {
                rows = (TrainingRow[])rows.Clone();
                rows[0] = corpus.Rows(budget, lengths.LongestTrainingSource, "train")
                    .First(x => !x.Excluded && x.Row.RecordId == lengths.LongestTrainingRecordId).Row;
            }
            var batch = EncodeBatch(rows, plan, RecordsAt(plan, step), policy, lengths, tokenizer,
                shape && i == 2 ? plan.MaximumTokens : 0, budget);
            double input = Stopwatch.GetElapsedTime(start).TotalSeconds;
            int mask = batch.Examples.Aggregate(0, (m, e) => m | 1 << (int)e.Type);
            heads = heads.Advance(mask);
            var snapshot = shape ? null : stream.Snapshot() with { Heads = heads };
            if (snapshot != null) CorpusSchedule.Validate(snapshot, RecordsAt(plan, offset+i+1), plan);
            yield return new(batch, BatchDigest(batch, budget), snapshot, heads, input);
            if ((i+1) % 16 == 0 || i+1 == count)
                Console.WriteLine($"encoded={i+1}/{count} records={stream.Completed}");
        }
    }
}
