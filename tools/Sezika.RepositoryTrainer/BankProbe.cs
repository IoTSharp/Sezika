using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record TransferArm(string Encoder, string WeightsSha, bool KeepHead,
    DiagnosticGroup? Before, DiagnosticGroup After, DiagnosticGroup? OldBefore, DiagnosticGroup OldDomain, long Updates, double AdaptSeconds)
{
    public int? PanelSeed { get; init; }
    public int? FrozenPrototypeMatches { get; init; }
    public string? SupportSha256 { get; init; }
}
internal sealed record TransferReport(string Status, string Device, string ExeSha, string DataSha, int Pid,
    DateTime StartedUtc, int TrainRows, int DevelopmentRows, TransferArm[] Arms, bool QualityAccepted, bool Calibrated);
[JsonSerializable(typeof(TransferReport))]
internal partial class TransferJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // Diagnostic adaptation only. Recreate all AdamW moments and never mutate the source snapshots.
    internal static void BankProbe(string root, string bankSha, string baseModel, string gpu, string output, RunBudget budget, bool panels=false)
    {
        var file = Data.Within(root,panels?"bank-panels.jsonl":"bank.jsonl");
        int classes=panels?12:6;
        int expected=panels?384:144;
        if (File.Exists(output) || Directory.Exists(output) || Data.FileHash(file,budget)!=bankSha)
            throw new InvalidDataException("Fresh destination and pinned bank inputs required.");
        var bank = new List<TrainingRow>();
        var families = new HashSet<string>(StringComparer.Ordinal);
        var states = new HashSet<string>(StringComparer.Ordinal);
        var labels = new Dictionary<string,string>(StringComparer.Ordinal);
        string StateKey(TrainingRow row) => Data.Hash(row.State.Normalize().Trim().ToUpperInvariant());
        if(panels)
        {
            var prior=Data.Within(root,"bank.jsonl");
            if(Data.FileHash(prior,budget)!="2de6b5aca4b1402655e3c92bfe32585420d541b96937771b96605831dd69cbe5")
                throw new InvalidDataException("Prior family exclusion file differs.");
            foreach(var text in File.ReadLines(prior).Take(145))
            {
                budget.Check();
                var row=JsonSerializer.Deserialize(text,TrainerJson.Default.TrainingRow) ?? throw new InvalidDataException();
                families.Add(row.Family);
                states.Add(StateKey(row));
            }
            if(families.Count!=144)throw new InvalidDataException("Prior exclusion count differs.");
        }
        foreach (var line in File.ReadLines(file).Take(expected+1))
        {
            budget.Check();
            var row = JsonSerializer.Deserialize(line,TrainerJson.Default.TrainingRow) ?? throw new InvalidDataException("Bank row missing.");
            Corpus.Validate(row);
            if (row.Type!=MarkerQuestionType.Choice || row.Source?.OriginalSplit!="train" ||
                row.Source.Dataset!="PolyAI-LDN/task-specific-datasets" ||
                row.Source.FileSha256!="b06e26ac675513959a63135f11b94ea7786ed02da65db93a5650d8838cbc664b" ||
                row.Candidates.Length!=classes || row.Target.Count(x=>x==1)!=1 || !families.Add(row.Family) || !states.Add(StateKey(row)))
                throw new InvalidDataException("Duplicate or unexpected bank record.");
            foreach(var c in row.Candidates)
                if(!labels.TryAdd(c.Id,c.Text) && labels[c.Id]!=c.Text) throw new InvalidDataException("Inconsistent label.");
            bank.Add(row);
        }
        if (bank.Count!=expected || labels.Count!=classes) throw new InvalidDataException("Unexpected task size.");
        TrainingRow[] Split(string split,int count)
        {
            var selected=bank.Where(row=>row.Split==split).ToArray();
            var groups=selected.GroupBy(row=>row.Candidates[Array.IndexOf(row.Target,1f)].Id).ToArray();
            if (groups.Length!=classes || groups.Any(g=>g.Count()!=count)) throw new InvalidDataException("Bank quota differs.");
            return selected;
        }
        var train=Split("train",panels?24:8);
        var held=Split("development",panels?8:16);
        var original=OpenRows(root,budget);
        if(original.Train.Concat(original.Dev).Any(r=>states.Contains(StateKey(r))))
            throw new InvalidDataException("Exact normalized duplicate in the source tasks.");
        var old=original.Dev.Where(r=>r.Source!.Dataset=="snipsco/nlu-benchmark").Take(32).ToArray();
        if(old.Length!=32) throw new InvalidDataException("Prior sample absent.");
        using var model=IndependentModelLoader.Load(baseModel,new(){Kernel=EncoderKernelMode.Scalar},budget.Token);
        FullEncoderExample Encode(TrainingRow row,bool rotate)
        {
            var s=Workflow.Sequence(model.Tokenizer,row,512,rotate,budget);
            return new(s.Sequence.TokenIds,s.Sequence.MarkerPositions,row.Type,s.Target);
        }
        var allExamples=train.Select(r=>Encode(r,false)).ToArray();
        foreach (var row in held.Concat(old)) { budget.Check(); Encode(row,false); Encode(row,true); }
        using var device=CudaDevice.Open(0);
        GpuAdmission.RequireDevice(device.Info,gpu);
        var baseline=device.GetMemorySnapshot();
        const ulong memory=16UL*1024*1024*1024;
        GpuAdmission.RequireMemory(baseline.FreeBytes,memory);
        var results=new List<TransferArm>();
        void ProbeArm(string encoder, string weightsSha, ModernBertWeights weights, float[]? head,
            FullEncoderExample[] examples,int? seed,int? prototype,string support)
        {
            budget.Check();
            Console.WriteLine($"probe {encoder},keep_head={head!=null}");
            using var trainer=new CudaFullEncoderTrainer(device,model.Encoder.Config,weights,head,memory,budget.Token);
            DiagnosticGroup Measure(TrainingRow[] rows)
            {
                string source=rows[0].Source!.Dataset;
                var observed=new List<Observation>();
                foreach(var row in rows)
                {
                    budget.Check();
                    FullEncoderPrediction Forward(bool rotate)
                    {
                        var x=Encode(row,rotate);
                        return trainer.Evaluate(x.Ids,x.Markers,x.Type,x.Target,budget.Token);
                    }
                    observed.Add(new(new(source,row,Data.Hash(row.RecordId)),Forward(false),Forward(true)));
                    if(observed.Count%32==0)Console.WriteLine($"evaluation {source} {observed.Count}/{rows.Length}");
                }
                return Summarize(source,"Choice","en",observed,budget);
            }
            var before=head==null?null:Measure(held);
            var oldBefore=head==null?null:Measure(old);
            var clock=Stopwatch.StartNew();
            for(int step=0;step<examples.Length/4;step++)
            {
                budget.Check();
                trainer.BackwardBatch(examples.AsSpan(step*4,4).ToArray(),120,budget.Token);
                trainer.ApplyAdamW(1e-5f,1e-3f,0.01f,budget.Token);
            }
            clock.Stop();
            if(trainer.CompletedUpdates!=examples.Length/4)throw new InvalidDataException("Few-shot updates incomplete.");
            var after=Measure(held);
            var retention=Measure(old);
            results.Add(new TransferArm(encoder,weightsSha,head!=null,before,after,oldBefore,retention,trainer.CompletedUpdates,clock.Elapsed.TotalSeconds)
                {PanelSeed=seed,FrozenPrototypeMatches=prototype,SupportSha256=support});
            Console.WriteLine($"completed {encoder},keep_head={head!=null},matches={after.TopMatches}/{after.Rows},changed={after.ChangedCandidate}");
        }
        void Compare(string encoder,string sha,ModernBertWeights weights,float[]? head)
        {
            int[] seeds=panels?[17,41,73]:[0];
            var n=classes*8;
            for(int i=0;i<seeds.Length;i++)
            {
                budget.Check();
                var subset=train.AsSpan(i*n,n).ToArray();
                var examples=allExamples.AsSpan(i*n,n).ToArray();
                if(subset.GroupBy(r=>r.Candidates[Array.IndexOf(r.Target,1f)].Id).Count(g=>g.Count()==8)!=classes)
                    throw new InvalidDataException("Unbalanced support panel.");
                var support=Data.Hash(string.Join("\n",subset.Select(r=>r.RecordId)));
                int? seed=panels?seeds[i]:null;
                int? prototype=panels?PrototypeProbe.Matches(device,model.Encoder.Config,weights,model.Tokenizer,subset,held,budget):null;
                Console.WriteLine($"seed={seed},support={support},frozen_prototype={prototype}");
                ProbeArm(encoder,sha,weights,null,examples,seed,prototype,support);
                if(head!=null)ProbeArm(encoder,sha,weights,head,examples,seed,null,support);
                Reclaimed(device,baseline);
            }
        }
        void Candidate(string folder,string run,string sha)
        {
            budget.Check();
            var checkpoint=Data.Within(root,folder+"/checkpoint");
            var json=Data.Within(checkpoint,"checkpoint.json");
            if(Data.FileHash(json,budget)!=sha)throw new InvalidDataException("Pinned checkpoint differs.");
            var cp=Assets.Read(json,TrainerJson.Default.CheckpointReceipt);
            if(cp.RunId!=run || cp.CompletedUpdates!=256 || cp.Config!=model.Encoder.Config ||
                cp.Inputs.BaseEncoderSha256!=model.EncoderSha256 || cp.Inputs.TokenizerSha256!=model.TokenizerSha256 ||
                cp.Inputs.BackwardManifestSha256!=CudaFullEncoderTrainer.BackwardManifestSha256)
                throw new InvalidDataException("Candidate incompatible.");
            using var tensor=new TensorFile(Data.Within(checkpoint,"weights.safetensors"),cp.WeightsSha256,budget);
            var weights=Assets.LoadWeights(tensor,cp.Config,budget,out var head);
            try
            {
                Compare(run,cp.WeightsSha256,weights,head);
            }
            finally {Assets.ClearWeights(weights);Array.Clear(head);}
        }
        Directory.CreateDirectory(output);
        Compare("mmBERT",model.EncoderSha256,model.Encoder.Weights,null);
        if(!panels) Candidate("train256","open-mix-20261215-r1","d6cdfdf146766410e4a53cdbed695e50800ca9c7d09c32d121327544bbe93520");
        Candidate("btrain256","open-mix-20261215-r2","1b656bd4cd93bba992aeb9b75a946f783a4f7786e0e593beba074626fd3a791a");
        Reclaimed(device,baseline);device.Dispose();
        using var process=Process.GetCurrentProcess();
        var receipt=new TransferReport("PASS_transient_adaptation_diagnostic_only",gpu,Data.FileHash(Environment.ProcessPath!,budget),
            bankSha,process.Id,process.StartTime.ToUniversalTime(),train.Length,held.Length,results.ToArray(),false,false);
        var path=Data.Within(output,"transfer.json");
        Data.WriteNew(path,receipt,TransferJson.Default.TransferReport);
        Console.WriteLine("transfer_sha256="+Data.FileHash(path,budget));
    }
}
