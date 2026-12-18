using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record PositionEvaluation(PositionMetrics Fixed,PositionMetrics Additional,
    DiagnosticGroup Massive,BooleanDiagnostics BoolQ);
internal sealed record PositionRun(string Mode,int Pid,DateTime StartedUtc,string BinarySha256,
    InputIdentity Inputs,CudaDeviceInfo Device,string AdditionalSha256,string ParentCursorSha256,
    string ProfileSha256,string? CursorSha256,int MaximumTokens,int InitialUpdates,BiasProgress Progress,
    int LogicalRows,int ExpandedRows,int Tokens,double? MeanLoss,double ComputeSeconds,double SaveSeconds,
    ulong PeakBytes,PositionEvaluation? Evaluation,bool ExperimentalOnly=true,bool QualityAccepted=false,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] ConsistencyStats? Consistency=null);

[JsonSerializable(typeof(PositionRun))]
internal partial class PositionJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    private const string NewSnliSha="057f44d7adaeb1041ea3e74193d625d4eea1b215789fd2e6c763ae55e0797517";
    private const string NextSnliSha="6aa0acd4a923ade8d5537588a8d20a13f3a3cf952b5786b7907c0cb23b9326ab";
    private const string PositionRunId="bias-v5-snli-six-orders-from-1536-v1";

    private static TrainingRow[] ExtraSnli(string path,TrainingRow[] frozen,RunBudget budget,TrainingRow[]? previous=null)
    {
        string sha=previous==null?NewSnliSha:NextSnliSha;
        if(new FileInfo(path).Length!=(previous==null?65007:64550) || Data.FileHash(path,budget)!=sha ||
            previous is {Length:not 64} || frozen.Length!=BiasRows.Maximum)
            throw new InvalidDataException("Extra development cohort mismatch.");
        var ids=new HashSet<string>(StringComparer.Ordinal);
        var families=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var states=new HashSet<string>(StringComparer.Ordinal);
        foreach(var r in frozen.Concat(previous??[]))
        {
            budget.Check();
            ids.Add(r.RecordId);
            families.Add(r.Family);
            states.Add(BiasRows.StateKey(r.State));
        }
        var result=new TrainingRow[64];
        var group=BiasRows.Groups.Single(g=>g.Source==SnliSource && g.Split=="development");
        var isolation=new BiasRows.Isolation();
        using var reader=new StreamReader(path,new UTF8Encoding(false,true));
        for(int i=0;i<result.Length;i++)
        {
            budget.Check();
            var row=JsonSerializer.Deserialize(reader.ReadLine()??throw new EndOfStreamException(),
                TrainerJson.Default.TrainingRow)??throw new InvalidDataException("Null row.");
            isolation.Admit(row,group);
            if(!ids.Add(row.RecordId) || !families.Add(row.Family) || !states.Add(BiasRows.StateKey(row.State)) ||
                row.Candidates.Length!=3 || UniqueMaximum(row.Target,3)<0)
                throw new InvalidDataException("Non-independent SNLI family, ID, state or invalid candidates.");
            result[i]=row;
        }
        if(reader.ReadLine()!=null || Data.FileHash(path,budget)!=sha)
            throw new InvalidDataException("Additional development denominator changed.");
        return result;
    }

    internal static int RunPosition(string[] args)
    {
        if(args.Length!=13 || args[1] is not ("profile" or "replay" or "baseline" or "smoke" or "train" or "evaluate") ||
            !int.TryParse(args[7],out int end) || !int.TryParse(args[11],out int seconds) || seconds is <1 or >10800)
            throw new ArgumentException("v5-position profile|replay|baseline|smoke|train|evaluate frozen-root extra-jsonl checkpoint cursor-sha output end profile profile-sha gpu seconds cancel");
        bool gated=args[0]=="v5-gated";
        bool consistency=gated || args[0]=="v5-consistency";
        string runId=gated?GatedRunId:consistency?ConsistencyRunId:PositionRunId;
        string mode=args[1],root=Path.GetFullPath(args[2]),parent=args[5],dest=Path.GetFullPath(args[6]),gpu=args[10];
        bool profile=mode=="profile", train=mode=="train", evaluate=mode is "evaluate" or "baseline";
        bool ancestor=parent==ForkCursor || parent==ReferenceCursor;
        string stop=Data.Within(Path.GetDirectoryName(dest)!,"STOP");
        if(Path.Exists(dest) || Path.Exists(stop) || parent.Length!=64 ||
            (profile ? args[8]!="-" || args[9]!="-" : args[9].Length!=64 || args[8]=="-") ||
            (train ? end<=ForkStep || end>FinalStep : end!=0) ||
            (mode=="baseline" && !ancestor) || (mode=="evaluate" && ancestor) ||
            (mode is "profile" or "replay" or "smoke" && parent!=ForkCursor) ||
            (train && parent==ReferenceCursor))
            throw new InvalidDataException("Wrong position branch, output or bounds.");
        using var budget=new RunBudget(seconds,args[12]);
        void Check()
        {
            budget.Check();
            if(!train && Path.Exists(stop)) throw new OperationCanceledException("Position STOP.");
        }
        Check();
        var exe=Data.FileHash(Environment.ProcessPath!,budget);
        var original=Data.Within(root,"p4-data/result.json");
        if(Data.FileHash(original,budget)!=FrozenProfile) throw new InvalidDataException("Original profile changed.");
        var proof=Assets.Read(original,ExperimentJson.Default.BiasResult);
        var frozen=BiasRows.Load(Data.Within(root,"rows.jsonl"),BiasPackage,budget);
        var extra=ExtraSnli(args[3],frozen,budget);
        var stream=BiasSchedule.Build(frozen,"sqrt",budget);
        var dev=frozen.Where(x=>x.Split=="development").ToArray();
        var final=ProgressAt(stream,8,FinalStep,budget);
        CheckEndpoint(final);
        var start=ProgressAt(stream,8,ForkStep,budget);
        if(start.Snli!=1418 || final.Snli-start.Snli!=630 || proof.Device.Uuid!=gpu ||
            proof.Inputs.OrderSha256!=Data.Hash(string.Join("\n",stream.Select(x=>x.Row.RecordId))) ||
            proof.Inputs.BackwardManifestSha256!=CudaFullEncoderTrainer.BackwardManifestSha256)
            throw new InvalidDataException("Source, GPU, order or PTX mismatch.");
        var inputs=proof.Inputs with {PlanSha256=Data.Hash(string.Join("\n",runId,exe,
            proof.Inputs.PlanSha256,FrozenProfile,ForkCursor,NewSnliSha,"sqrt-8-FP32-1e-5-1e-3-0.01-mean-of-six"))};
        using var model=IndependentModelLoader.Load(Data.Within(root,"base"),new(){Kernel=EncoderKernelMode.Scalar},budget.Token);
        if(model.EncoderSha256!=inputs.BaseEncoderSha256 || model.TokenizerSha256!=inputs.TokenizerSha256)
            throw new InvalidDataException("Base model differs.");
        var plan=new RunPlan(runId,root,BiasPackage,Data.Within(root,"base"),
            "4db6b523d60b7da10ace99a27c4d1544e62aa51c",BiasRows.Dataset,"e2e5bc97d62dfbd4e2bbd070542324bb544e6b32",
            17,FinalStep,BiasLimit,256,64,1e-5f,1e-3f,0.01f,LaptopBudget,gpu,true);
        int maximum=proof.MaximumTokens;
        FullEncoderExample Encode(TrainingRow row,bool rotate=false)
        {
            Check();
            var x=Workflow.Sequence(model.Tokenizer,row,BiasLimit,rotate,budget,true);
            if(x.Sequence.TokenIds.Length>maximum) throw new InvalidDataException("Outside measured sequence envelope.");
            return new(x.Sequence.TokenIds,x.Sequence.MarkerPositions,row.Type,x.Target);
        }
        (TrainingRow Row,float Weight)[] Batch(int step)
        {
            int count=Math.Min(8,stream.Length-step*8);
            return PositionBatch(stream.AsSpan(step*8,count),budget);
        }
        FullEncoderExample? longest=null;
        if(profile)
        {
            int expanded=0;
            for(int i=ForkStep;i<FinalStep;i++)
            {
                var batch=Batch(i);
                foreach(var item in batch)
                {
                    var x=Encode(item.Row);
                    if(longest==null || x.Ids.Length>longest.Ids.Length) longest=x;
                }
                expanded+=batch.Length;
                if(i==ForkStep || i%128==0) Console.WriteLine($"Profile step={i} expanded={expanded}");
            }
            if(expanded!=8592 || longest==null) throw new InvalidDataException("Incomplete profile.");
            foreach(var row in dev.Concat(extra))
            {
                if(row.Source!.Dataset==SnliSource)
                {
                    foreach(var order in Orders)
                        _=Encode(row with {Candidates=order.Select(i=>row.Candidates[i]).ToArray(),
                            Target=order.Select(i=>row.Target[i]).ToArray()});
                }
                else
                {
                    _=Encode(row);
                    if(row.Type==MarkerQuestionType.Choice) _=Encode(row,true);
                }
            }
            Console.WriteLine($"Profile rows={expanded}, longest={longest.Ids.Length}, pressure test={maximum}");
        }
        else
        {
            if(Data.FileHash(args[8],budget)!=args[9]) throw new InvalidDataException("Profile SHA mismatch.");
            var tested=Assets.Read(args[8],PositionJson.Default.PositionRun);
            if(tested is not {Mode:"profile",InitialUpdates:ForkStep,Progress.Updates:ForkStep+2,
                    ParentCursorSha256:ForkCursor,AdditionalSha256:NewSnliSha,CursorSha256:null} ||
                (consistency && tested.Consistency is not {Groups:2,Forwards:12,Tokens:>0}) ||
                (gated && (tested.Consistency?.Gate is not {Enabled:>=0,Disabled:>=0} gate ||
                    gate.Enabled+gate.Disabled!=2)) ||
                tested.Inputs!=inputs || tested.Device!=proof.Device || tested.BinarySha256!=exe ||
                tested.PeakBytes is 0 or >LaptopBudget || tested.MaximumTokens!=maximum)
                throw new InvalidDataException("Position profile differs.");
        }

        using var process=Process.GetCurrentProcess();
        using var device=CudaDevice.Open(0);
        if(device.Info!=proof.Device) throw new InvalidDataException("Wrong device.");
        var baseline=device.GetMemorySnapshot();
        GpuAdmission.RequireMemory(baseline.FreeBytes,LaptopBudget);
        int initial,completed,expandedRows=0,tokens=0;
        double compute,loss=0,save=0;
        string? digest=null;
        PositionEvaluation? evaluation=null;
        var totals=consistency && !evaluate && mode!="replay"?new ConsistencyTotals(gated):null;
        using(var trainer=new CudaFullEncoderTrainer(device,model.Encoder.Config,model.Encoder.Weights,
            maximumOwnedBytes:LaptopBudget,cancellationToken:budget.Token))
        {
            initial=LoadBiasCheckpoint(args[4],parent,ancestor?FrozenProfile:args[9],
                ancestor?plan with {RunId="bias-v5-17-sqrt-b8"}:plan,ancestor?proof.Inputs:inputs,trainer,stream,8,budget);
            if(initial<ForkStep || (train && end<=initial) || (!ancestor && initial==ForkStep))
                throw new InvalidDataException("Invalid parent progress.");
            var timer=Stopwatch.StartNew();
            completed=initial;
            if(evaluate)
            {
                FullEncoderPrediction Predict(TrainingRow row,bool rotate=false)
                {
                    if(row.Split!="development") throw new InvalidDataException("Development only.");
                    var x=Encode(row,rotate);
                    return trainer.Evaluate(x.Ids,x.Markers,x.Type,x.Target,budget.Token);
                }
                var fixedSet=ScorePositions(dev.Where(r=>r.Source!.Dataset==SnliSource).ToArray(),r=>Predict(r),budget);
                var independent=ScorePositions(extra,r=>Predict(r),budget);
                var observations=new List<Observation>();
                foreach(var row in dev.Where(r=>r.Source!.Dataset=="AmazonScience/massive"))
                    observations.Add(new(new(row.Source!.Dataset,row,Data.Hash(row.RecordId)),Predict(row),Predict(row,true)));
                var massive=Summarize("AmazonScience/massive","Choice",null,observations,budget);
                var boolean=BooleanDevelopment(dev.Where(r=>r.Source!.Dataset==BiasRows.BoolQ).ToArray(),r=>Predict(r),budget);
                if(fixedSet.Rows!=64 || fixedSet.Families!=10 || independent.Families!=64 ||
                    massive.Rows!=64 || boolean.Metrics.Rows!=913 || trainer.CompletedUpdates!=initial)
                    throw new InvalidDataException("Evaluation changed state or cohort.");
                evaluation=new(fixedSet,independent,massive,boolean);
                compute=timer.Elapsed.TotalSeconds;
                digest=parent;
            }
            else
            {
                if(train && new DriveInfo(Path.GetPathRoot(dest)!).AvailableFreeSpace<6L*1024*1024*1024)
                    throw new IOException("Insufficient free space for independent branch checkpoint.");
                if(!train) end=initial+(profile?2:1);
                for(int step=initial;step<end;step++)
                {
                    Check();
                    if(train && (Path.Exists(stop) || budget.RemainingSeconds<160))
                    {
                        if(step==initial) throw new OperationCanceledException();
                        break;
                    }
                    var items=mode=="replay" && !consistency?stream.AsSpan(step*8,8).ToArray():Batch(step);
                    var examples=items.Select(x=>Encode(x.Row)).ToArray();
                    var weights=items.Select(x=>x.Weight).ToArray();
                    if(profile && step==initial+1)
                    {
                        if(items[0].Row.Source!.Dataset==SnliSource)
                            throw new InvalidDataException("Pressure row must be outside a permutation group.");
                        var x=longest!;
                        examples[0]=x with {Ids=x.Ids.Concat(Enumerable.Repeat(model.Tokenizer.EosId,maximum-x.Ids.Length)).ToArray()};
                        weights[0]=1;
                    }
                    double entropy=totals?.Prepare(items,examples,weights,trainer,budget)??0;
                    var result=trainer.BackwardWeightedBatch(examples,weights,120,budget.Token);
                    double objective=result.Loss-entropy;
                    if(!double.IsFinite(objective) || objective< -1e-5)
                        throw new ArithmeticException("Invalid training objective.");
                    if(mode=="replay" && (result.TokenCount!=(consistency?1767:1362) ||
                        Math.Abs(result.Loss-(consistency?0.7150441066535844:0.7198017789708893))>1e-9))
                        throw new InvalidDataException("First original update did not reproduce.");
                    if(profile && step==initial+1 && !trainer.ReadParameter("model.layers.0.attn.Wqkv.weight",true).Any(x=>float.IsFinite(x) && x!=0))
                        throw new ArithmeticException("Missing encoder gradient.");
                    trainer.ApplyActiveAdamW(plan.EncoderRate,plan.HeadRate,plan.WeightDecay,budget.Token);
                    completed=checked((int)trainer.CompletedUpdates);
                    expandedRows+=items.Length;
                    tokens+=result.TokenCount;
                    loss+=objective;
                    if(completed==initial+1 || completed%8==0 || completed==end)
                        Console.WriteLine($"step={completed}/{end} expanded={expandedRows} tokens={tokens} loss={objective:R} seconds={timer.Elapsed.TotalSeconds:F2}");
                }
                compute=timer.Elapsed.TotalSeconds;
                if(train)
                {
                    var p=ProgressAt(stream,8,completed,budget);
                    var prev=ProgressAt(stream,8,initial,budget);
                    if(totals!=null)
                    {
                        var stats=totals.Report(completed-initial);
                        if(stats.Groups!=p.Snli-prev.Snli || stats.Forwards!=stats.Groups*6)
                            throw new InvalidDataException("Missing consensus group.");
                    }
                    if(trainer.CompletedHeadUpdates!=p.Heads || expandedRows!=p.Records-prev.Records+5*(p.Snli-prev.Snli))
                        throw new InvalidDataException("Order expansion or head clocks differ.");
                    timer.Restart();
                    var cp=Assets.SaveCheckpoint(dest,plan,inputs,trainer,budget,ProgressDigest(p));
                    var cursor=Data.Within(dest,"cursor.json");
                    Data.WriteNew(cursor,new BiasCheckpoint(Data.FileHash(cp,budget),args[9],p),ExperimentJson.Default.BiasCheckpoint);
                    digest=Data.FileHash(cursor,budget);
                    save=timer.Elapsed.TotalSeconds;
                }
            }
        }
        Reclaimed(device,baseline);
        var progress=ProgressAt(stream,8,completed,budget);
        var report=new PositionRun(mode,process.Id,process.StartTime.ToUniversalTime(),exe,inputs,device.Info,
            NewSnliSha,parent,args[9],digest,maximum,initial,progress,progress.Records-ProgressAt(stream,8,initial,budget).Records,
            expandedRows,tokens,completed==initial?null:loss/(completed-initial),compute,save,
            device.GetMemorySnapshot().PeakOwnedBytes,evaluation,Consistency:totals?.Report(completed-initial));
        if(!train) Directory.CreateDirectory(dest);
        var resultPath=Data.Within(dest,"result.json");
        Data.WriteNew(resultPath,report,PositionJson.Default.PositionRun);
        Console.WriteLine($"Position {mode} step={completed} sha={Data.FileHash(resultPath,budget)}");
        return train && end!=completed?3:0;
    }
}
