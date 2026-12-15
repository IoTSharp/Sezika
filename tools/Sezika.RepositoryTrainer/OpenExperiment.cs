using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record OpenReport(string Command, string RunId, InputIdentity Inputs, string ExecutableSha256,
    string Device, int Pid, DateTime StartedUtc, int MaximumLength, int InitialUpdates, int CompletedUpdates,
    int TrainingRows, int Tokens, double? MeanBatchLoss, double ComputeSeconds, double SaveSeconds,
    string? CheckpointSha256, string? EvaluationSample, DiagnosticGroup[] Development, bool QualityAccepted, bool Calibrated)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public OpenSetGroup[]? OpenSet { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public OpenSetGroup[]? MissingAnswer { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int? RemovedTargetsInPlan { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? StateEncoding { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ExtractSha256 { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int? AugmentationSeed { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int? MaskedRowsInPlan { get; init; }
}

[JsonSerializable(typeof(OpenReport))]
internal partial class OpenJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    private const string IntentDigest = "eaad08cfc9d12cad93c81a11f249c9249f41f4c4b1fcfd0a0bd92cacaf0a641d";
    private const string ReasoningDigest = "e70e22f608a32582763f44beba8f6101779b41f76c29f624445d6bb2bc1bbe7c";
    private const int OpenSteps = 256;
    private const int OpenBatch = 4;
    private const int OpenLimit = 1024;
    private const string OpenRun = "open-mix-20261215-r1";

    // A finite two-task ablation. Only the pinned extracts are accepted, independently
    // of any host paths or previous full-corpus training plans.
    private static (TrainingRow[] Train, TrainingRow[] Dev) OpenRows(string root, RunBudget budget)
    {
        var families = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var states = new Dictionary<string,string>(StringComparer.Ordinal);
        TrainingRow[] Load(string name, string digest, string source, int train, int development)
        {
            var path = Data.Within(root, name);
            if (Data.FileHash(path, budget) != digest) throw new InvalidDataException("Open dataset digest differs.");
            using var reader = File.OpenText(path);
            var rows = new TrainingRow[train + development];
            for (int i = 0; i < rows.Length; i++)
            {
                budget.Check();
                var line = reader.ReadLine() ?? throw new InvalidDataException("Early EOF.");
                var row = JsonSerializer.Deserialize(line, TrainerJson.Default.TrainingRow) ?? throw new InvalidDataException("Empty row.");
                Corpus.Validate(row);
                var normalized = Data.Hash(row.State.Normalize().Trim().ToUpperInvariant());
                if (row.Source?.Dataset != source || row.Type != MarkerQuestionType.Choice ||
                    (row.Split == "train" && row.Source.OriginalSplit != "train") ||
                    !ids.Add(row.RecordId) || !families.Add(row.Family) ||
                    (states.TryGetValue(normalized, out var previous) && previous != row.Split))
                    throw new InvalidDataException("Unbound row, duplicate family or split leak.");
                states[normalized] = row.Split;
                rows[i] = row;
                if ((i+1)%2000==0) Console.WriteLine($"checked {source} rows={i+1}/{rows.Length}");
            }
            if (reader.ReadLine() != null || rows.Count(r => r.Split == "train") != train)
                throw new InvalidDataException("Split or file count differs.");
            return rows.OrderBy(r => Data.Hash(OpenRun + "\n" + r.RecordId), StringComparer.Ordinal).ToArray();
        }
        var intents = Load("intent.jsonl", IntentDigest, "snipsco/nlu-benchmark", 4900, 980);
        var reasoning = Load("reasoning.jsonl", ReasoningDigest, "google-deepmind/AQuA", 5000, 252);
        TrainingRow[] Pair(string split, int count)
        {
            var left = intents.Where(r => r.Split == split).Take(count);
            var right = reasoning.Where(r => r.Split == split).Take(count);
            var result = left.Zip(right).SelectMany(pair => new[] {pair.First, pair.Second}).ToArray();
            if (result.Length != 2*count) throw new InvalidDataException("Balanced mix incomplete.");
            return result;
        }
        return (Pair("train", OpenSteps * OpenBatch / 2), Pair("development", 128));
    }

    internal static void OpenExperiment(string command, string root, string baseModel, string gpu, string output,
        string? profile, string? profileSha, string? saved, string? savedSha, int updates, int perSource, RunBudget budget,
        string permutation, string? multilingualSha = null)
    {
        var profiling = command == "open-profile";
        var training = command == "open-train";
        if (Directory.Exists(output) || File.Exists(output) || (saved == null) != (savedSha == null) ||
            (profiling && saved != null) || (!profiling && !training && saved == null) ||
            (!profiling && (profile == null || profileSha == null || Data.FileHash(profile, budget) != profileSha)))
            throw new InvalidDataException("Fresh output, paired snapshot hashes and pinned profile required.");
        int? hybridSeed = permutation switch { "hybrid-17" => 17, "hybrid-43" => 43, _ => null };
        var unicode = hybridSeed.HasValue || permutation is "unicode" or "unicode-withhold";
        var multi = unicode || permutation is "multilingual" or "withhold";
        if (multi != (multilingualSha != null))
            throw new InvalidDataException("The multilingual arms require a pinned multilingual extract.");
        var steps = multi ? MultiSteps : OpenSteps;
        int removed = 0;
        var (rows, dev) = multi
            ? MultilingualRows(root, multilingualSha!, permutation is "withhold" or "unicode-withhold", budget, out removed, hybridSeed)
            : OpenRows(root, budget);
        var run = permutation switch
        {
            "original" => OpenRun,
            "balanced" => "open-mix-20261215-r2",
            "multilingual" => "decision-20261215-r3",
            "withhold" => "decision-20261215-r4",
            "unicode" => "decision-20261215-r5",
            "unicode-withhold" => "decision-20261215-r6",
            "hybrid-17" => Hybrid17,
            "hybrid-43" => Hybrid43,
            _ => throw new InvalidDataException("Unknown training arm.")
        };
        // Keep the same record sample/order across arms. Only the presentation of training choices varies.
        if (permutation=="balanced" || multi)
            for (var i=0;i<rows.Length;i++) rows[i]=ChoicePermutation.Permute(rows[i],hybridSeed ?? 17,i/(multi ? OpenBatch : 2),budget);
        using var model = IndependentModelLoader.Load(baseModel, new(){Kernel=EncoderKernelMode.Scalar}, budget.Token);
        var exe = Data.FileHash(Environment.ProcessPath!, budget);
        if (multi && (model.EncoderSha256!="6168c84d2498cdacdcafee16b71a69b5c1636ad569bfabaf2855f5ce7dabd528" ||
            model.TokenizerSha256!="197d4cc5406ee12cc50c8b5511f2393cc32d9db321545979ce041c1199178356"))
            throw new InvalidDataException("Unexpected pretrained model.");
        var dataSha = multilingualSha ?? Data.Hash(IntentDigest + "\n" + ReasoningDigest);
        var order = Data.Hash(string.Join("\n", rows.Select(r=>r.RecordId)));
        var inputs = new InputIdentity(Data.Hash(run + "\n" + exe + "\nbatch4-mean-1e-5-1e-3-wd0.01"),dataSha,
            dataSha, model.EncoderSha256, model.TokenizerSha256, order, CudaFullEncoderTrainer.BackwardManifestSha256);
        var memory = (multi ? 10UL : 16UL) * 1024 * 1024 * 1024;
        var plan = new RunPlan(run, root, dataSha, baseModel, exe[..40], dataSha[..40], "c5955035435e2bf121cde7f3c8863ef52ff35d82",
            hybridSeed ?? 17, steps, OpenLimit, 128, 32, 1e-5f, 1e-3f, 0.01f, memory, gpu, true);
        var initial = 0;
        if (saved != null)
        {
            var path = Data.Within(saved, "checkpoint.json");
            if (Data.FileHash(path,budget)!=savedSha) throw new InvalidDataException("Snapshot digest differs.");
            var cp = Assets.Read(path, TrainerJson.Default.CheckpointReceipt);
            if (cp.Inputs!=inputs || cp.RunId!=run || cp.CompletedUpdates <1 || cp.CompletedUpdates>steps || cp.Config!=model.Encoder.Config)
                throw new InvalidDataException("Snapshot identity differs.");
            initial = checked((int)cp.CompletedUpdates);
        }
        if (training && initial+updates>steps) throw new InvalidDataException("Stage exceeds immutable run.");
        var missing = multi ? MissingAnswers(dev,budget) : [];
        FullEncoderExample Encode(TrainingRow row, bool rotate)
        {
            var s = Workflow.Sequence(model.Tokenizer, row, OpenLimit, rotate, budget, unicode);
            return new(s.Sequence.TokenIds, s.Sequence.MarkerPositions, row.Type, s.Target);
        }
        int longest = 0;
        FullEncoderExample? longestExample = null;
        if (profiling)
        {
            int checkedRows = 0;
            foreach (var row in rows.Concat(dev).Concat(missing))
            {
                budget.Check();
                foreach (var rotate in new[]{false,true})
                {
                    var item=Encode(row,rotate);
                    if (item.Ids.Length > longest) longest=item.Ids.Length;
                    if (row.Split=="train" && (longestExample==null || item.Ids.Length>longestExample.Ids.Length)) longestExample=item;
                }
                if (++checkedRows%128==0) Console.WriteLine($"strict scan={checkedRows}/{rows.Length+dev.Length+missing.Length},max={longest}");
            }
        }
        else
        {
            var bound = Assets.Read(profile!, OpenJson.Default.OpenReport);
            if (bound.Command!="open-profile" || bound.Inputs!=inputs || bound.ExecutableSha256!=exe || bound.Device!=gpu ||
                bound.MaximumLength is <2 or >OpenLimit || bound.CompletedUpdates!=2 || bound.CheckpointSha256!=null)
                throw new InvalidDataException("Reprofile on this exact GPU and binary.");
            longest = bound.MaximumLength;
        }
        Directory.CreateDirectory(output);
        using var process = Process.GetCurrentProcess();
        using var device = CudaDevice.Open(0);
        GpuAdmission.RequireDevice(device.Info, gpu);
        var baseline=device.GetMemorySnapshot();
        GpuAdmission.RequireMemory(baseline.FreeBytes, memory);
        var sums = new List<DiagnosticGroup>();
        OpenSetGroup[]? openSet = null, missingAnswer = null;
        string? digest=savedSha, sample=null;
        int tokens=0, completed=initial;
        double loss=0, compute=0, save=0;
        using (var trainer=new CudaFullEncoderTrainer(device,model.Encoder.Config,model.Encoder.Weights,maximumOwnedBytes:memory,cancellationToken:budget.Token))
        {
            if (saved!=null)
            {
                // A final checkpoint may be reloaded for evaluation only.
                Assets.Restore(saved,training?plan:plan with { MaximumUpdates=steps+1 },inputs,trainer,budget);
                if(trainer.CompletedUpdates!=initial)throw new InvalidDataException("Restore mismatch.");
            }
            if (profiling || training)
            {
                var end=profiling?2:initial+updates;
                for (int step=initial;step<end;step++)
                {
                    budget.Check();
                    var batch=new FullEncoderExample[OpenBatch];
                    for (int j=0;j<OpenBatch;j++)
                    {
                        var row=rows[step*OpenBatch+j];
                        if(row.Split!="train")throw new InvalidDataException("Held-out row.");
                        batch[j]=Encode(row, ((step+j/2)&1)==1);
                    }
                    if(profiling && step==1)
                    {
                        var example=longestExample!;
                        batch[0]=example with { Ids=example.Ids.Concat(Enumerable.Repeat(model.Tokenizer.EosId,longest-example.Ids.Length)).ToArray() };
                    }
                    var timer=Stopwatch.StartNew();
                    var result=trainer.BackwardBatch(batch,180,budget.Token);
                    if(profiling && step==1 && !trainer.ReadParameter("model.layers.0.attn.Wqkv.weight",true).Any(x=>float.IsFinite(x)&&x!=0))
                        throw new ArithmeticException("No gradient in encoder.");
                    budget.Check();
                    trainer.ApplyAdamW(plan.EncoderRate,plan.HeadRate,plan.WeightDecay,budget.Token);
                    compute+=timer.Elapsed.TotalSeconds;
                    completed=checked((int)trainer.CompletedUpdates);
                    tokens+=result.TokenCount;loss+=result.Loss;
                    if (completed==initial+1 || completed%8==0 || completed==end)
                        Console.WriteLine($"open GPU update={completed}/{end},batch=4,loss={result.Loss:R},tokens={tokens},compute_s={compute:F3}");
                }
                if(training)
                {
                    var timer=Stopwatch.StartNew();
                    var cp=Assets.SaveCheckpoint(Data.Within(output,"checkpoint"),plan,inputs,trainer,budget);
                    digest=Data.FileHash(cp,budget);
                    save=timer.Elapsed.TotalSeconds;
                }
            }
            else if (multi)
            {
                sample=Data.Hash(string.Join("\n",dev.Select(r=>r.RecordId)));
                float[] Predict(TrainingRow row,bool rotated)
                {
                    var x=Encode(row,rotated);
                    return trainer.Evaluate(x.Ids,x.Markers,x.Type,x.Target,budget.Token).Probabilities;
                }
                openSet=OpenSetMetrics.EvaluateProbabilities(dev,Predict,budget);
                missingAnswer=OpenSetMetrics.EvaluateProbabilities(missing,Predict,budget);
            }
            else
            {
                var samples=dev.Take(2*perSource).ToArray();
                sample=Data.Hash(string.Join("\n",samples.Select(r=>r.RecordId)));
                var observed=new List<Observation>();
                foreach(var row in samples)
                {
                    budget.Check();
                    FullEncoderPrediction Forward(bool rotate)
                    {
                        var input=Encode(row,rotate);
                        return trainer.Evaluate(input.Ids,input.Markers,input.Type,input.Target,budget.Token);
                    }
                    observed.Add(new(new(row.Source!.Dataset,row,Data.Hash(row.RecordId)),Forward(false),Forward(true)));
                    if(observed.Count%16==0) Console.WriteLine($"open development={observed.Count}/{samples.Length}");
                }
                foreach(var group in observed.GroupBy(o=>o.Item.Source))
                    sums.Add(Summarize(group.Key,"Choice","en",group,budget));
            }
        }
        Reclaimed(device,baseline);device.Dispose();
        var count=completed-initial;
        var report=new OpenReport(command,run,inputs,exe,gpu,process.Id,process.StartTime.ToUniversalTime(),longest,
            initial,completed,count*OpenBatch,tokens,count==0?null:loss/count,compute,save,digest,sample,sums.ToArray(),false,false)
            {OpenSet=openSet,MissingAnswer=missingAnswer,RemovedTargetsInPlan=multi?removed:null,
                StateEncoding=multi ? (unicode ? "json-unicode-v1" : "json-default-v1") : null,ExtractSha256=multilingualSha,
                AugmentationSeed=hybridSeed,MaskedRowsInPlan=hybridSeed.HasValue?rows.Count(r=>r.Candidates.Length==8):null};
        var reportPath=Data.Within(output,"result.json");
        Data.WriteNew(reportPath,report,OpenJson.Default.OpenReport);
        Console.WriteLine(JsonSerializer.Serialize(report,OpenJson.Default.OpenReport));
        Console.WriteLine("report_sha256="+Data.FileHash(reportPath,budget));
    }
}
