using System.Diagnostics;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record BiasProgress(int Updates, int Records, HeadUpdateCounts Heads, int BoolQYes, int BoolQNo,
    int Civil, int Emotions, int Massive, int Snli, int HelpSteer);
internal sealed record BiasCheckpoint(string CheckpointSha256, string ProfileSha256, BiasProgress Progress);
internal sealed record BiasResult(string Mode, string Arm, int BatchSize, InputIdentity Inputs, string BinarySha256,
    CudaDeviceInfo Device, ulong PeakBytes, int MaximumTokens, int MaximumTested, int Pid, DateTime StartedUtc,
    int InitialUpdates, BiasProgress Progress, int Tokens, double? MeanLoss, double ComputeSeconds, double SaveSeconds,
    string? CursorSha256, BooleanDiagnostics? BoolQ, DiagnosticGroup[] Choices, bool ExperimentalOnly = true,
    bool QualityAccepted = false, bool Calibrated = false,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] LabelTrace? Labels=null);

[JsonSerializable(typeof(BiasCheckpoint))]
[JsonSerializable(typeof(BiasProgress))]
[JsonSerializable(typeof(BiasResult))]
internal partial class ExperimentJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // Private six-source ablation. This run never consumes or advances a v4 optimizer.
    private const string BiasPackage = "7cfce4369791065a7da310bc3de4a8866436786878851b83883319303546a8c5";
    // Four FP32 parameter buffers and a single retained frame for the measured
    // 1920-token maximum need about 5342 MiB. Keep the extra GiB reservation independent.
    private const ulong LaptopBudget = 5440UL * 1024 * 1024;
    private const int BiasLimit = 4096;

    private static BiasProgress ProgressAt((TrainingRow Row, float Weight)[] stream, int batch, int completed, RunBudget budget)
    {
        if (batch is not (4 or 8 or 16) || completed < 0 || completed > (BiasRows.Train + batch - 1) / batch ||
            stream.Length != BiasRows.Train) throw new InvalidDataException("Invalid v5 cursor.");
        int yes=0, no=0, civil=0, emotions=0, massive=0, snli=0, help=0, choice=0, boolean=0, score=0;
        int count = Math.Min(completed * batch, stream.Length);
        for (int start=0; start<count; start+=batch)
        {
            budget.Check();
            bool c=false, b=false, s=false;
            for (int j=start; j<Math.Min(start+batch,count); j++)
            {
                var row = stream[j].Row;
                if (row.Split!="train") throw new InvalidDataException("Held-out example in v5.");
                switch (row.Source!.Dataset)
                {
                    case BiasRows.BoolQ: if (row.Target[1] == 1f) yes++; else no++; b=true; break;
                    case "google/civil_comments": civil++; b=true; break;
                    case "google-research-datasets/go_emotions": emotions++; b=true; break;
                    case "AmazonScience/massive": massive++; c=true; break;
                    case "stanfordnlp/snli": snli++; c=true; break;
                    case "nvidia/HelpSteer": help++; s=true; break;
                    default: throw new InvalidDataException("Unexpected source.");
                }
            }
            if(c) choice++;
            if(b) boolean++;
            if(s) score++;
        }
        return new(completed,count,new(choice,boolean,score),yes,no,civil,emotions,massive,snli,help);
    }

    private static string ProgressDigest(BiasProgress progress) =>
        Data.Hash(System.Text.Json.JsonSerializer.Serialize(progress,ExperimentJson.Default.BiasProgress));

    private static int LoadBiasCheckpoint(string root, string cursorSha, string profileSha, RunPlan plan,
        InputIdentity inputs, CudaFullEncoderTrainer trainer, (TrainingRow Row,float Weight)[] stream, int batch, RunBudget budget)
    {
        var cursorPath = Data.Within(root,"cursor.json");
        var path = Data.Within(root,"checkpoint.json");
        if (Data.FileHash(cursorPath,budget)!=cursorSha) throw new InvalidDataException("Cursor SHA mismatch.");
        var cursor = Assets.Read(cursorPath,ExperimentJson.Default.BiasCheckpoint);
        if (cursor.ProfileSha256!=profileSha || Data.FileHash(path,budget)!=cursor.CheckpointSha256)
            throw new InvalidDataException("v5 profile or receipt differs.");
        var cp = Assets.Read(path,TrainerJson.Default.CheckpointReceipt);
        var p = cursor.Progress;
        if (cp.SchemaVersion!=1 || cp.RunId!=plan.RunId || cp.Inputs!=inputs || cp.Config!=trainer.Config ||
            cp.CompletedUpdates!=p.Updates || cp.CorpusScheduleSha256!=ProgressDigest(p) ||
            p!=ProgressAt(stream,batch,p.Updates,budget))
            throw new InvalidDataException("Training identity, batch, order, or head clocks differ.");
        p.Heads.Validate(p.Updates);
        using var weights = new TensorFile(Data.Within(root,"weights.safetensors"),cp.WeightsSha256,budget);
        using var moments = new TensorFile(Data.Within(root,"moments.safetensors"),cp.MomentsSha256,budget);
        weights.RequireNames(trainer.Parameters.Select(x=>x.Name));
        moments.RequireNames(trainer.Parameters.SelectMany(x=>new[]{"first."+x.Name,"second."+x.Name}));
        trainer.RestoreActiveState(p.Updates,p.Heads,(x,kind)=>kind==FullEncoderStateKind.Weight
            ? weights.Read(x.Name,x.Shape,budget)
            : moments.Read((kind==FullEncoderStateKind.FirstMoment?"first.":"second.")+x.Name,x.Shape,budget),budget.Token);
        if (trainer.CompletedUpdates!=p.Updates || trainer.CompletedHeadUpdates!=p.Heads)
            throw new InvalidDataException("v5 restore mismatch.");
        Console.WriteLine($"Restored step={p.Updates}, rows={p.Records}, heads={p.Heads}");
        return p.Updates;
    }

    internal static int RunBiasSeed(string[] args)
    {
        if (args.Length != 16 || args[0] != "v5-seed" || !int.TryParse(args[15], out var seed) || seed is not (17 or 29 or 41))
            throw new ArgumentException("v5-seed mode arm batch rows base gpu output end profile profile-sha checkpoint cursor-sha seconds cancel-file seed");
        var core = new string[15];
        core[0] = "v5";
        Array.Copy(args, 1, core, 1, 14);
        return RunBias(core, seed);
    }

    internal static int RunBias(string[] args, int seedOverride = 17)
    {
        bool factors=args[0]=="v5-factors";
        bool labels = factors || args[0]=="v5-labels";
        int seed=seedOverride, candidateSeed=0;
        if (args.Length != (factors?20:labels?19:15) || args[1] is not ("scan" or "profile" or "train" or "evaluate" or "study" or "speed" or "smoke") ||
            (factors && (args[16]!="six" || !int.TryParse(args[19],out candidateSeed) ||
                candidateSeed is not (17 or 29 or 41) || (args[1]=="train" && (args[8]!="16" || args[11]!="-")))) ||
            (labels && (args[1] is not ("profile" or "train" or "evaluate") || args[2]!="sqrt" || args[3]!="8" ||
                !int.TryParse(args[15],out seed) || seed is not (17 or 29 or 41) ||
                args[16] is not ("single" or "six" or "balanced" or "focal"))) ||
            args[2] is not ("sqrt" or "unit" or "two" or "four" or "legacy24" or "bool-balanced" or "position-control") ||
            !int.TryParse(args[3],out int batch) || batch is not (4 or 8 or 16) ||
            !int.TryParse(args[8],out int end) || !int.TryParse(args[13],out int seconds) || seconds is <1 or >14400)
            throw new ArgumentException("v5 scan|profile|train|evaluate|smoke|speed|study arm batch rows base gpu output end profile profile-sha checkpoint cursor-sha seconds cancel-file (arm: sqrt|unit|two|four|legacy24|bool-balanced|position-control; seeds: 17|29|41; v5-labels appends seed single|six|balanced|focal previous-dev next-dev, v5-factors requires six and appends candidate-seed)");
        using var budget = new RunBudget(seconds,args[14]);
        var mode=args[1];
        var arm=args[2];
        bool profile = mode=="profile", train = mode=="train", evaluate = mode=="evaluate";
        bool diagnostic = mode is "study" or "speed" or "smoke";
        var gpu = args[6];
        var output=Path.GetFullPath(args[7]);
        var stop=Path.Combine(Path.GetDirectoryName(output)!,"STOP");
        int total=(BiasRows.Train+batch-1)/batch;
        if (Path.Exists(output) || (train && Path.Exists(stop)) ||
            (train ? end<1 || end>total : end!=0) ||
            (diagnostic && (arm!="sqrt" || batch!=8 || args[11]!="-" || Path.Exists(stop))) ||
            ((train || evaluate || diagnostic) ? args[9]=="-" || args[10].Length!=64 : args[9]!="-" || args[10]!="-") ||
            (args[11]=="-" ? args[12]!="-" || evaluate : args[12].Length!=64 || !(train || evaluate)))
            throw new InvalidDataException("Require fresh output, exact stage bounds and SHA-bound inputs.");
        var rows=BiasRows.Load(args[4],BiasPackage,budget);
        string recipe=labels?args[16]:"single";
        var stream=factors?FactorStream(rows,seed,candidateSeed,budget):
            BiasSchedule.Build(rows,arm,budget,seed,recipe is "balanced" or "focal");
        var study=labels?new LabelStudy(seed,recipe,rows,args[17],args[18],budget,candidateSeed):null;
        var dev=rows.Where(x=>x.Split=="development").ToArray();
        var orderMaterial = arm == "bool-balanced"
            ? string.Join("\n", stream.Select(x => FormattableString.Invariant($"{x.Row.RecordId}:{x.Weight:R}")))
            : string.Join("\n", stream.Select(x => x.Row.RecordId));
        var order=Data.Hash(orderMaterial);
        var final=ProgressAt(stream,batch,total,budget);
        if (final is not { Records:17730,BoolQYes:5330,BoolQNo:3184,Massive:2048,Snli:2048,Civil:2048,Emotions:2048,HelpSteer:1024 } ||
            (batch==8 && final.Heads!=new HeadUpdateCounts(2216,2217,1024))) throw new InvalidDataException("Bad v5 endpoint.");
        Console.WriteLine($"v5 {arm} batch={batch} order={order} endpoint={final}");
        if(mode=="scan")
        {
            if (arm=="sqrt" && batch==8) CheckStudyExposure(rows,stream,budget);
            return 0;
        }
        var run=factors?$"bias-v5-factors-fixed29-o{seed}-c{candidateSeed}-six-b8-v1":
            labels?$"bias-v5-labels-{seed}-{recipe}-b8-v1":$"bias-v5-{seed}-{arm}-b{batch}";
        var exe=Data.FileHash(Environment.ProcessPath!,budget);
        using var model=IndependentModelLoader.Load(args[5],new(){Kernel=EncoderKernelMode.Scalar},budget.Token);
        if(model.EncoderSha256!=IndependentModelLoader.ConvertedEncoderSha256 || model.TokenizerSha256!=IndependentModelLoader.TokenizerSha256)
            throw new InvalidDataException("Unexpected base model.");
        var inputs=new InputIdentity(Data.Hash(run+"\n"+exe+"\n"+gpu+"\nactive-mean-unicode-1e-5-1e-3-wd0.01"),
            BiasPackage,BiasPackage,model.EncoderSha256,model.TokenizerSha256,order,CudaFullEncoderTrainer.BackwardManifestSha256);
        var plan=new RunPlan(run,Path.GetDirectoryName(Path.GetFullPath(args[4]))!,BiasPackage,args[5],
            labels?"671bf7d2b0690d86c93c2741116841a3fa244dcd":"4db6b523d60b7da10ace99a27c4d1544e62aa51c",
            BiasRows.Dataset,"e2e5bc97d62dfbd4e2bbd070542324bb544e6b32",
            seed,total,BiasLimit,256,64,1e-5f,1e-3f,0.01f,LaptopBudget,gpu,true);
        FullEncoderExample Encode(TrainingRow row,bool rotate=false)
        {
            var x=Workflow.Sequence(model.Tokenizer,row,BiasLimit,rotate,budget,true);
            return new(x.Sequence.TokenIds,x.Sequence.MarkerPositions,row.Type,x.Target);
        }
        FullEncoderExample? longestTrain=null;
        int longest=0, scanned=0;
        if(profile)
        {
            foreach(var row in stream.Select(x=>x.Row).Concat(dev))
            {
                budget.Check();
                if(++scanned>BiasRows.Maximum) throw new InvalidDataException("Record bound.");
                var x=Encode(row);
                if(row.Split=="train" && (longestTrain==null || longestTrain.Ids.Length<x.Ids.Length)) longestTrain=x;
                longest=Math.Max(longest,x.Ids.Length);
                if(row.Split=="development" && row.Type==MarkerQuestionType.Choice)
                    longest=Math.Max(longest,Encode(row,true).Ids.Length);
                if(scanned==1 || scanned%1024==0 || scanned==rows.Length)
                    Console.WriteLine($"Strict Unicode rows={scanned}/{rows.Length} max={longest}");
            }
            if(scanned!=rows.Length || longestTrain==null) throw new InvalidDataException("Incomplete length scan.");
            if(study!=null) longest=Math.Max(longest,study.Profile(stream,r=>Encode(r)));
        }
        // SaveCheckpoint owns creation of its destination and rejects any existing directory.
        if(!train) Directory.CreateDirectory(output);
        using var process=Process.GetCurrentProcess();
        using var device=CudaDevice.Open(0);
        var baseline=device.GetMemorySnapshot();
        // An explicit, private laptop experiment only. The v4 corpus hardware gate is unchanged.
        if(device.Info.Uuid!=gpu || gpu.Length!=32) throw new InvalidDataException("Wrong GPU.");
        if(device.Info.Name=="NVIDIA GeForce RTX 4070 Laptop GPU")
        {
            if(device.Info.ComputeCapabilityMajor!=8 || device.Info.ComputeCapabilityMinor!=9 || device.Info.DriverVersion<12080)
                throw new InvalidDataException("Expected Ada and CUDA 12.8+.");
        }
        else GpuAdmission.RequireDevice(device.Info,gpu);
        Console.WriteLine($"device={device.Info} free={baseline.FreeBytes} limit={plan.MaximumOwnedBytes}");
        GpuAdmission.RequireMemory(baseline.FreeBytes,plan.MaximumOwnedBytes);
        if(!profile)
        {
            if(Data.FileHash(args[9],budget)!=args[10]) throw new InvalidDataException("Profile SHA mismatch.");
            var proof=Assets.Read(args[9],ExperimentJson.Default.BiasResult);
            if(proof.Mode!="profile" || proof.Inputs!=inputs || proof.BinarySha256!=exe || proof.Device!=device.Info ||
                (factors && proof.Labels?.Factors?.CandidateSeed!=candidateSeed) ||
                (labels && (proof.Labels is not {PreviousSha256:NewSnliSha,NextSha256:NextSnliSha} trace ||
                    trace.Seed!=seed || trace.Recipe!=recipe || trace.PreUpdate.Rows!=proof.Progress.Snli)) ||
                proof.MaximumTokens is <2 or >BiasLimit || proof.MaximumTested!=proof.MaximumTokens ||
                proof.PeakBytes>plan.MaximumOwnedBytes || proof.Progress.Updates!=2 || proof.CursorSha256!=null)
                throw new InvalidDataException("Profile differs. Repeat on the pinned hardware.");
            longest=proof.MaximumTokens;
        }
        if(diagnostic)
        {
            RunStudy(mode,output,stop,inputs,exe,args[10],rows,stream,device,model.Encoder.Config,
                model.Encoder.Weights,Encode,longest,budget);
            Reclaimed(device,baseline);
            return 0;
        }
        int initial=0, tokens=0, completed=0;
        double compute=0, save=0, loss=0;
        string? digest=null;
        BooleanDiagnostics? diagnosis=null;
        var choices=new List<DiagnosticGroup>();
        using(var trainer=new CudaFullEncoderTrainer(device,model.Encoder.Config,model.Encoder.Weights,
            maximumOwnedBytes:plan.MaximumOwnedBytes,cancellationToken:budget.Token))
        {
            if(args[11]!="-")
            {
                initial=LoadBiasCheckpoint(args[11],args[12],args[10],plan,inputs,trainer,stream,batch,budget);
                if(factors && initial!=16) throw new InvalidDataException("Only a complete factor endpoint may be evaluated.");
                digest=args[12];
            }
            completed=initial;
            var timer=Stopwatch.StartNew();
            if(evaluate)
            {
                FullEncoderPrediction Forward(TrainingRow row,bool rotate)
                {
                    if(row.Split!="development") throw new InvalidDataException("Evaluation only.");
                    var x=Encode(row,rotate);
                    if(x.Ids.Length>longest) throw new InvalidDataException("Beyond profile.");
                    return trainer.Evaluate(x.Ids,x.Markers,x.Type,x.Target,budget.Token);
                }
                diagnosis=BooleanDevelopment(dev.Where(r=>r.Source!.Dataset==BiasRows.BoolQ).ToArray(),r=>Forward(r,false),budget);
                study?.Measure(initial,trainer,r=>Encode(r),longest);
                var observations=new List<Observation>();
                foreach(var row in dev.Where(r=>r.Type==MarkerQuestionType.Choice))
                {
                    budget.Check();
                    observations.Add(new(new(row.Source!.Dataset,row,Data.Hash(row.RecordId)),Forward(row,false),Forward(row,true)));
                    if(observations.Count%32==0) Console.WriteLine($"Choice={observations.Count}/128");
                }
                foreach(var group in observations.GroupBy(o=>o.Item.Source))
                    choices.Add(Summarize(group.Key,"Choice",null,group,budget));
                if(observations.Count!=128 || choices.Count!=2 || trainer.CompletedUpdates!=initial)
                    throw new InvalidDataException("Incomplete evaluation.");
                Console.WriteLine($"BoolQ={diagnosis.Metrics} pairs={diagnosis.PairsCorrect}/6");
                compute=timer.Elapsed.TotalSeconds;
            }
            else
            {
                if(profile) end=2;
                if(end<=initial) throw new InvalidDataException("Stage must advance.");
                if(train && new DriveInfo(Path.GetPathRoot(output)!).AvailableFreeSpace<6L*1024*1024*1024)
                    throw new IOException("Insufficient disk for a new checkpoint.");
                for(int step=initial;step<end;step++)
                {
                    budget.Check();
                    if(train && (Path.Exists(stop) || budget.RemainingSeconds<140))
                    {
                        if(step==initial) throw new OperationCanceledException();
                        break;
                    }
                    int n=Math.Min(batch,stream.Length-step*batch);
                    var batchItems=recipe=="single"?stream.AsSpan(step*batch,n).ToArray():
                        PositionBatch(stream.AsSpan(step*batch,n),budget);
                    var examples=new FullEncoderExample[batchItems.Length];
                    var weights=new float[batchItems.Length];
                    for(int j=0;j<examples.Length;j++)
                    {
                        var item=batchItems[j];
                        if(item.Row.Split!="train") throw new InvalidDataException("Split leak.");
                        examples[j]=Encode(item.Row);
                        if(examples[j].Ids.Length>longest) throw new InvalidDataException("Beyond GPU profile.");
                        weights[j]=item.Weight;
                    }
                    if(profile && step==1)
                    {
                        if(batchItems[0].Row.Source!.Dataset==SnliSource) throw new InvalidDataException("Pressure row in SNLI group.");
                        var x=longestTrain!;
                        examples[0]=x with { Ids=x.Ids.Concat(Enumerable.Repeat(model.Tokenizer.EosId,longest-x.Ids.Length)).ToArray() };
                        weights[0]=1;
                    }
                    double correction=study?.BeforeUpdate(stream.AsSpan(step*batch,n),batchItems,trainer,
                        r=>Encode(r),weights,longest)??0;
                    if(factors && train) study!.Probe(step+1,batchItems,examples,weights,trainer);
                    var result=trainer.BackwardWeightedBatch(examples,weights,120,budget.Token);
                    if(profile && step==1 && !trainer.ReadParameter("model.layers.0.attn.Wqkv.weight",true).Any(v=>float.IsFinite(v) && v!=0))
                        throw new ArithmeticException("Missing encoder gradient.");
                    budget.Check();
                    trainer.ApplyActiveAdamW(plan.EncoderRate,plan.HeadRate,plan.WeightDecay,budget.Token);
                    completed=checked((int)trainer.CompletedUpdates);
                    double objective=result.Loss-correction;
                    if(!double.IsFinite(objective) || objective< -1e-5) throw new ArithmeticException("Invalid batch objective.");
                    loss+=objective;
                    tokens+=result.TokenCount;
                    if(study!=null && train && (factors || completed is 1 or 16 or 64 or 128 || completed==end))
                        study.Measure(completed,trainer,r=>Encode(r),longest);
                    if(completed==initial+1 || completed%8==0 || completed==end)
                        Console.WriteLine($"v5 {mode} updates={completed}/{end} records={Math.Min(batch*completed,stream.Length)} loss={objective:R} tokens={tokens} elapsed={timer.Elapsed.TotalSeconds:F2}s");
                }
                compute=timer.Elapsed.TotalSeconds;
                if(train)
                {
                    var p=ProgressAt(stream,batch,completed,budget);
                    if(trainer.CompletedHeadUpdates!=p.Heads) throw new InvalidDataException("Head clocks differ.");
                    timer.Restart();
                    var cp=Assets.SaveCheckpoint(output,plan,inputs,trainer,budget,ProgressDigest(p));
                    var cursor=Data.Within(output,"cursor.json");
                    Data.WriteNew(cursor,new BiasCheckpoint(Data.FileHash(cp,budget),args[10],p),ExperimentJson.Default.BiasCheckpoint);
                    digest=Data.FileHash(cursor,budget);
                    save=timer.Elapsed.TotalSeconds;
                }
            }
        }
        Reclaimed(device,baseline);
        var peak=device.GetMemorySnapshot().PeakOwnedBytes;
        var info=device.Info;
        device.Dispose();
        var report=new BiasResult(mode,arm,batch,inputs,exe,info,peak,longest,profile?longest:0,process.Id,
            process.StartTime.ToUniversalTime(),initial,ProgressAt(stream,batch,completed,budget),tokens,
            completed==initial?null:loss/(completed-initial),compute,save,digest,diagnosis,choices.ToArray(),
            Labels:study?.Report(ProgressAt(stream,batch,completed,budget).Snli-ProgressAt(stream,batch,initial,budget).Snli));
        var destination=Data.Within(output,"result.json");
        Data.WriteNew(destination,report,ExperimentJson.Default.BiasResult);
        Console.WriteLine($"v5 {mode} completed={completed} peak={peak} save_s={save:F2} sha={Data.FileHash(destination,budget)}");
        return train && end!=completed ? 3 : 0;
    }
}
