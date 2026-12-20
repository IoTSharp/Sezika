using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record StudyPoint(string Arm, float BooleanRate, int Interval, BiasProgress Scheduled,
    int OmittedComments, int AddedTrainingRows, string? PairSourceSha256, int Tokens,
    double EncodeSeconds, double BackwardSeconds, double OptimizerSeconds, double Loss,
    string HeadSha256, double EvaluationSeconds, BooleanDiagnostics? BoolQ, DiagnosticGroup[] Choices);
internal sealed record StudyChange(string Arm, int Step, PredictionChanges Changes, double AucDelta,
    double BalancedDelta, double PositiveRecallDelta, double NegativeRecallDelta, int PairDelta, int ChangedChoiceDelta);
internal sealed record StudyReport(string Mode, InputIdentity Inputs, string BinarySha256, string ProfileSha256,
    CudaDeviceInfo Device, int Pid, StudyPoint[] Points, StudyChange[] Comparisons, double? SpeedRatio,
    bool ExperimentalOnly=true, bool QualityAccepted=false, bool Calibrated=false);

[JsonSerializable(typeof(StudyReport))]
[JsonSerializable(typeof(StudyPoint))]
internal partial class StudyJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    private enum Treatment { Reference, LowerBoolean, BooleanBalanced, ExcludeComments, AddPairs, GroupedSync }

    internal static void CheckStudyExposure(TrainingRow[] rows,(TrainingRow Row,float Weight)[] stream,RunBudget budget)
    {
        var pairs=BiasTrainingPairs.Build(rows,budget);
        int extras=0,omissions=0;
        void Inspect(int step)
        {
            budget.Check();
            var standard=StudyBatch(Treatment.Reference,step,stream,pairs,budget);
            var lower=StudyBatch(Treatment.LowerBoolean,step,stream,pairs,budget);
            var balanced=StudyBatch(Treatment.BooleanBalanced,step,stream,pairs,budget);
            var filtered=StudyBatch(Treatment.ExcludeComments,step,stream,pairs,budget);
            var extended=StudyBatch(Treatment.AddPairs,step,stream,pairs,budget);
            var kept=standard.Where(x=>x.Row.Type!=MarkerQuestionType.Boolean ||
                x.Row.Source!.Dataset==BiasRows.BoolQ).ToArray();
            if(!standard.SequenceEqual(lower) || !standard.SequenceEqual(stream.AsSpan(8*step,8).ToArray()) ||
                !balanced.Select(x=>x.Row).SequenceEqual(standard.Select(x=>x.Row)) ||
                !filtered.Select(x=>x.Row).SequenceEqual(kept.Select(x=>x.Row)) ||
                !extended.Take(8).Select(x=>x.Row).SequenceEqual(standard.Select(x=>x.Row)) ||
                !extended.Skip(8).Select(x=>x.Row).SequenceEqual(pairs.Skip(extras).Take(step%4==0?2:0)))
                throw new InvalidDataException("Study exposure or order differs.");
            static bool Same(float w,int count,float original)=>Math.Abs(w/count-original/8f)<1e-7f;
            if(!balanced.Select((item,i) =>
                    item.Row.Source?.Dataset == BiasRows.BoolQ
                        ? Math.Abs(item.Weight / standard[i].Weight - BiasSchedule.BooleanClassWeight(item.Row)) < 1e-6f
                        : Math.Abs(item.Weight - standard[i].Weight) < 1e-6f).All(x=>x) ||
                !filtered.Select((item,i)=>Same(item.Weight,filtered.Length,kept[i].Weight)).All(x=>x) ||
                !extended.Select((item,i)=>Same(item.Weight,extended.Length,i<8?standard[i].Weight:1f)).All(x=>x))
                throw new InvalidDataException("Shared example gradient changed.");
            extras+=extended.Length-8;
            omissions+=8-filtered.Length;
        }
        Inspect(0);
        if(extras!=2 || omissions!=1) throw new InvalidDataException("Unexpected tiny treatment.");
        for(int i=1;i<128;i++)
        {
            Inspect(i);
            if((i+1)%32==0) Console.WriteLine($"Study exposure={i+1}/128 extra={extras} omitted={omissions}");
        }
        if(extras!=64 || omissions!=232) throw new InvalidDataException("Study denominator differs.");
    }

    // All shared samples keep their original contribution w/8. Never replace an excluded
    // comment with another task, and never downweight shared samples when adding supervision.
    private static (TrainingRow Row,float Weight)[] StudyBatch(Treatment arm,int step,
        (TrainingRow Row,float Weight)[] stream,TrainingRow[] pairs,RunBudget budget)
    {
        budget.Check();
        if(step is <0 or >=128 || stream.Length<(step+1)*8 || pairs.Length!=64)
            throw new InvalidDataException("Expected complete bounded study inputs.");
        var batch=new List<(TrainingRow Row,float Weight)>(10);
        foreach(var item in stream.AsSpan(step*8,8))
        {
            if(item.Row.Split!="train") throw new InvalidDataException("Split leak.");
            if(arm==Treatment.ExcludeComments &&
                item.Row.Source!.Dataset is "google/civil_comments" or "google-research-datasets/go_emotions") continue;
            batch.Add(item);
        }
        // One pair every fourth step, without repetition or development feedback.
        if(arm==Treatment.AddPairs && step%4==0)
        {
            int i=step/4*2;
            batch.Add((pairs[i],1f));
            batch.Add((pairs[i+1],1f));
        }
        if(batch.Count is <6 or >10 || batch.Any(x=>x.Row.Split!="train") ||
            !batch.Any(x=>x.Row.Source!.Dataset==BiasRows.BoolQ))
            throw new InvalidDataException("Unexpected study batch.");
        return batch.Select(x =>
        {
            float weight = x.Weight;
            if (arm == Treatment.BooleanBalanced && x.Row.Source?.Dataset == BiasRows.BoolQ)
                weight *= BiasSchedule.BooleanClassWeight(x.Row);
            return (x.Row, weight * (batch.Count / 8f));
        }).ToArray();
    }

    private static void RunStudy(string mode,string output,string stop,InputIdentity inputs,string exe,
        string profile,TrainingRow[] rows,(TrainingRow Row,float Weight)[] stream,CudaDevice device,
        ModernBertConfig config,ModernBertWeights weights,Func<TrainingRow,bool,FullEncoderExample> encode,
        int longest,RunBudget budget)
    {
        bool smoke=mode=="smoke",speed=mode=="speed";
        if(!smoke && !speed && mode!="study") throw new InvalidDataException("Unknown study mode.");
        var pairs=BiasTrainingPairs.Build(rows,budget);
        var dev=rows.Where(r=>r.Split=="development").ToArray();
        var boolean=dev.Where(r=>r.Source!.Dataset==BiasRows.BoolQ).ToArray();
        var choice=dev.Where(r=>r.Type==MarkerQuestionType.Choice).ToArray();
        if(boolean.Length!=913 || choice.Length!=128) throw new InvalidDataException("Wrong dev cohort.");
        FullEncoderExample Encode(TrainingRow r,bool rotate)
        {
            budget.Check();
            var x=encode(r,rotate);
            if(x.Ids.Length>longest) throw new InvalidDataException("Example exceeds profile.");
            return x;
        }
        foreach(var item in pairs) _=Encode(item,false);
        Treatment[] arms=speed ? [Treatment.Reference,Treatment.GroupedSync,Treatment.GroupedSync,Treatment.Reference]
            : [Treatment.Reference,Treatment.LowerBoolean,Treatment.BooleanBalanced,Treatment.ExcludeComments,Treatment.AddPairs];
        int[] targets=smoke ? [1] : speed ? [9] : [16,64,128];
        var points=new List<StudyPoint>();
        var changes=new List<StudyChange>();
        var baseline=device.GetMemorySnapshot();
        void Check()
        {
            budget.Check();
            if(Path.Exists(stop)) throw new OperationCanceledException("Study STOP.");
        }
        for(int k=0;k<arms.Length;k++)
        {
            Check();
            var arm=arms[k];
            int interval=arm==Treatment.GroupedSync?4:1;
            float rate=arm==Treatment.LowerBoolean?2.5e-4f:1e-3f;
            Console.WriteLine($"Independent {mode} run={k+1}/{arms.Length} {arm} sync={interval} boolean={rate:R}");
            int omitted=0,added=0,tokens=0,measuredSteps=0;
            double encoding=0,backward=0,optimizer=0,loss=0;
            using(var trainer=new CudaFullEncoderTrainer(device,config,weights,interval,
                maximumOwnedBytes:LaptopBudget,cancellationToken:budget.Token))
            {
                for(int step=0;step<targets[^1];step++)
                {
                    Check();
                    long tick=Stopwatch.GetTimestamp();
                    var samples=StudyBatch(arm,step,stream,pairs,budget);
                    var examples=samples.Select(x=>Encode(x.Row,false)).ToArray();
                    var factors=samples.Select(x=>x.Weight).ToArray();
                    var next=Stopwatch.GetTimestamp();
                    var g=trainer.BackwardWeightedBatch(examples,factors,120,budget.Token);
                    var applied=Stopwatch.GetTimestamp();
                    trainer.ApplyActiveAdamW(1e-5f,1e-3f,rate,0.01f,budget.Token);
                    var end=Stopwatch.GetTimestamp();
                    // Both speed paths perform the same unmeasured warm-up update.
                    if(!speed || step>0)
                    {
                        encoding+=Stopwatch.GetElapsedTime(tick,next).TotalSeconds;
                        backward+=Stopwatch.GetElapsedTime(next,applied).TotalSeconds;
                        optimizer+=Stopwatch.GetElapsedTime(applied,end).TotalSeconds;
                        tokens+=g.TokenCount;
                        loss+=g.Loss;
                        measuredSteps++;
                    }
                    omitted+=Math.Max(0,8-samples.Length);
                    added+=Math.Max(0,samples.Length-8);
                    int completed=step+1;
                    if(step==0 || completed%8==0 || targets.Contains(completed))
                        Console.WriteLine($"{arm} step={completed}/{targets[^1]} tokens={tokens} backward={backward:F2}s adam={optimizer:F2}s");
                    if(!targets.Contains(completed)) continue;
                    var p=ProgressAt(stream,8,completed,budget);
                    if(trainer.CompletedHeadUpdates!=p.Heads || trainer.CompletedUpdates!=completed ||
                        omitted!=(arm==Treatment.ExcludeComments?p.Civil+p.Emotions:0) ||
                        added!=(arm==Treatment.AddPairs?2*((completed+3)/4):0))
                        throw new InvalidDataException("Training exposure or head clocks differ.");
                    var head=trainer.ReadParameter("head.linear.weight");
                    string digest=Data.Hash(MemoryMarshal.AsBytes(head.AsSpan()));
                    BooleanDiagnostics? diagnosis=null;
                    var groups=new List<DiagnosticGroup>();
                    var timer=Stopwatch.StartNew();
                    if(!speed)
                    {
                        FullEncoderPrediction Predict(TrainingRow row,bool rotate)
                        {
                            Check();
                            if(row.Split!="development") throw new InvalidDataException("Development only.");
                            var x=Encode(row,rotate);
                            return trainer.Evaluate(x.Ids,x.Markers,x.Type,x.Target,budget.Token);
                        }
                        diagnosis=BooleanDevelopment(smoke?boolean[..2]:boolean,r=>Predict(r,false),budget);
                        foreach(var group in choice.GroupBy(r=>r.Source!.Dataset))
                        {
                            var observations=new List<Observation>();
                            foreach(var row in group.Take(smoke?1:64))
                            {
                                observations.Add(new(new(group.Key,row,Data.Hash(row.RecordId)),Predict(row,false),Predict(row,true)));
                                if(observations.Count%32==0) Console.WriteLine($"{arm} {group.Key}={observations.Count}/64");
                            }
                            groups.Add(Summarize(group.Key,"Choice",null,observations,budget));
                        }
                        if(groups.Count!=2 || groups.Any(c=>c.Rows!=(smoke?1:64) || c.Rotations!=c.Rows) ||
                            trainer.CompletedUpdates!=completed || trainer.CompletedHeadUpdates!=p.Heads)
                            throw new InvalidDataException("Incomplete or mutating study evaluation.");
                    }
                    var point=new StudyPoint(arm.ToString(),rate,interval,p,omitted,added,
                        arm==Treatment.AddPairs?pairs[0].Source!.FileSha256:null,tokens,encoding,backward,optimizer,
                        loss/measuredSteps,digest,speed?0:timer.Elapsed.TotalSeconds,diagnosis,groups.ToArray());
                    Data.WriteNew(Data.Within(output,$"run{k+1}-s{completed}.json"),point,StudyJson.Default.StudyPoint);
                    if(!speed && !smoke && k>0)
                    {
                        var reference=points.Single(x=>x.Arm==nameof(Treatment.Reference) && x.Scheduled==p);
                        var a=reference.BoolQ!;
                        var b=diagnosis!;
                        var paired=ComparePredictions(a.Predictions,b.Predictions,budget);
                        if(paired.SampleSha256!=a.SampleSha256 || paired.SampleSha256!=b.SampleSha256 ||
                            paired.First!=a.Metrics || paired.Second!=b.Metrics)
                            throw new InvalidDataException("Mismatched study samples.");
                        changes.Add(new(point.Arm,completed,paired.Changes,(b.Metrics.RocAuc-a.Metrics.RocAuc)!.Value,
                            (b.Metrics.BalancedAccuracy-a.Metrics.BalancedAccuracy)!.Value,
                            (b.Metrics.Recall-a.Metrics.Recall)!.Value,(b.Metrics.Specificity-a.Metrics.Specificity)!.Value,
                            b.PairsCorrect-a.PairsCorrect,groups.Sum(x=>x.ChangedCandidate)-reference.Choices.Sum(x=>x.ChangedCandidate)));
                    }
                    points.Add(point);
                }
            }
            Reclaimed(device,baseline);
        }
        double? ratio=null;
        if(speed)
        {
            if(points.Any(x=>x.Tokens!=points[0].Tokens || x.HeadSha256!=points[0].HeadSha256 || x.Loss!=points[0].Loss))
                throw new InvalidDataException("Speed paths differ in tokens, mean loss or final head.");
            double Total(int interval)=>points.Where(x=>x.Interval==interval)
                .Sum(x=>x.EncodeSeconds+x.BackwardSeconds+x.OptimizerSeconds);
            ratio=Total(1)/Total(4);
        }
        Check();
        var report=new StudyReport(mode,inputs,exe,profile,device.Info,Environment.ProcessId,points.ToArray(),changes.ToArray(),ratio);
        Data.WriteNew(Data.Within(output,"result.json"),report,StudyJson.Default.StudyReport);
        Console.WriteLine($"Finished {mode} points={points.Count} comparisons={changes.Count} speedRatio={ratio:F4}");
    }
}
