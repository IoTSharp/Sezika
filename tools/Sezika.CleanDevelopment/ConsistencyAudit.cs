using System.Text.Json.Serialization;
using Sezika.Tooling;

namespace Sezika.RepositoryTrainer;

internal sealed record ConsistencyComparison(string Status, string ReferenceAuditSha256,
    string ReferenceTrainingSha256, string ReferenceEvaluationSha256, string TrainerSha256, string ProfileSha256,
    string TrainingSha256, string EvaluationSha256, string ParentCursorSha256, string CursorSha256,
    string CheckpointSha256, string WeightsSha256, string MomentsSha256, string AdditionalSha256,
    BiasProgress Progress, int LogicalRows, int ExpandedRows, int Tokens, ConsistencyStats Consistency,
    double ReferenceSeconds, double ExperimentalSeconds, double ComputeRatio, double ReferenceLoss,
    double ExperimentalLoss, PositionMetrics ReferenceFixed, PositionMetrics ExperimentalFixed,
    PositionMetrics ReferenceAdditional, PositionMetrics ExperimentalAdditional, DiagnosticGroup ReferenceMassive,
    DiagnosticGroup ExperimentalMassive, ComparedSample BoolQ, int ReferencePairs, int ExperimentalPairs,
    bool ExperimentalOnly=true, bool QualityAccepted=false, bool Calibrated=false);

[JsonSerializable(typeof(ConsistencyComparison))]
internal partial class ConsistencyAuditJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // The treatment changes the objective only. Its control is the six-order CE endpoint.
    internal static int AuditConsistency(string[] args)
    {
        bool gated=args[0]=="gated-audit";
        string branch=gated?GatedRunId:ConsistencyRunId;
        if(args.Length!=7 || !int.TryParse(args[5],out int seconds) || seconds is <1 or >900)
            throw new ArgumentException("consistency-audit log-root checkpoint prev-log-root new-report seconds cancel");
        using var budget=new RunBudget(seconds,args[6]);
        const string controlHash="074677ea3cfef6d02dcaaf85b7e942ed788011531226d91959b37c2358cb14a1";
        const string controlEvalHash="b1310d4810f182a9630abfbadd1ecd467f0c49e3a3bc5988d24359db46e308a6";
        string root=Path.GetFullPath(args[1]),checkpoint=Path.GetFullPath(args[2]),previous=Path.GetFullPath(args[3]);
        string destination=Path.GetFullPath(args[4]);
        if(Path.Exists(destination)) throw new IOException("Fresh audit destination required.");
        string Current(string name)=>Data.Within(root,name);
        string Old(string name)=>Data.Within(previous,name);
        string Pin(string path)=>Data.FileHash(path,budget);
        static bool SamePath(string x,string y)=>Path.GetFullPath(x)==Path.GetFullPath(y);

        if(Pin(Old("paired.json"))!=controlHash || Pin(Old("readback-data/result.json"))!=controlEvalHash ||
            Pin(Old("all6.result.json"))!="05ae9f4950c799d2beb062dd0d31b6382bc405bc7aaf97f35acd7d4e89e5d89c" ||
            Pin(Old("dev.jsonl"))!=NewSnliSha)
            throw new InvalidDataException("Six-order control, readback, receipt or development pin differs.");
        var pair=Assets.Read(Old("paired.json"),PositionAuditJson.Default.PositionComparison);
        var launch=Assets.Read(Old("all6.result.json"),ExecutionJsonContext.Default.ExecutionResult);
        var controlPath=Data.Within(launch.ArgumentList[6],"result.json");
        if(pair is not { Status:"PASS_MATCHED_PRIVATE_EXPERIMENT",QualityAccepted:false,
                ExperimentalSha256:controlEvalHash, LogicalRows:5442, ExpandedRows:8592, Tokens:1443836 } ||
            Pin(controlPath)!=pair.TrainingSha256)
            throw new InvalidDataException("Wrong control arm.");
        var control=Assets.Read(controlPath,PositionJson.Default.PositionRun);
        var controlRead=Assets.Read(Old("readback-data/result.json"),PositionJson.Default.PositionRun);
        CheckEndpoint(control.Progress);
        if(control.ParentCursorSha256!=ForkCursor || control.InitialUpdates!=ForkStep ||
            control.CursorSha256!=pair.CursorSha256 || controlRead.CursorSha256!=pair.CursorSha256 ||
            controlRead.Progress!=control.Progress || control.MeanLoss is null || control.ComputeSeconds<=0)
            throw new InvalidDataException("Control checkpoint or exposure differs.");
        var frozen=launch.ArgumentList[2];
        var fork=launch.ArgumentList[4];
        var parent=Assets.Read(Data.Within(fork,"cursor.json"),ExperimentJson.Default.BiasCheckpoint);
        if(Pin(Data.Within(fork,"cursor.json"))!=ForkCursor || parent.ProfileSha256!=FrozenProfile ||
            parent.Progress.Updates!=ForkStep || Pin(Data.Within(fork,"checkpoint.json"))!=parent.CheckpointSha256)
            throw new InvalidDataException("Fork identity differs.");
        var data=BiasRows.Load(Data.Within(frozen,"rows.jsonl"),BiasPackage,budget);
        var dev=data.Where(r=>r.Split=="development" && r.Source!.Dataset==BiasRows.BoolQ).ToArray();
        if(dev.Length!=BoolQRows) throw new InvalidDataException("Incomplete BoolQ input.");
        var profilePath=Current("profile-data/result.json");
        var proof=Assets.Read(profilePath,PositionJson.Default.PositionRun);
        string profileSha=Pin(profilePath);
        var original=Assets.Read(Data.Within(frozen,"p4-data/result.json"),ExperimentJson.Default.BiasResult);
        var expectedPlan=Data.Hash(string.Join("\n",branch,proof.BinarySha256,
            original.Inputs.PlanSha256,FrozenProfile,ForkCursor,NewSnliSha,"sqrt-8-FP32-1e-5-1e-3-0.01-mean-of-six"));
        if(Pin(Data.Within(frozen,"p4-data/result.json"))!=FrozenProfile || proof.Inputs.PlanSha256!=expectedPlan ||
            proof is not { Mode:"profile", InitialUpdates:ForkStep, Progress.Updates:ForkStep+2,
                CursorSha256:null, Consistency:{Groups:2,Forwards:12} } ||
            proof.Device!=control.Device || proof.MaximumTokens!=control.MaximumTokens ||
            proof.Inputs.PlanSha256==control.Inputs.PlanSha256 ||
            proof.Inputs!=(control.Inputs with {PlanSha256=proof.Inputs.PlanSha256}))
            throw new InvalidDataException("Expected matching hardware, data and a distinct objective.");

        var processes=new HashSet<(int,DateTime)>();
        (PositionRun Run,string Hash) Verify(string label,string mode,string source,string output,string cursor)
        {
            var receipt=Assets.Read(Current(label+".result.json"),ExecutionJsonContext.Default.ExecutionResult);
            var path=Data.Within(output,"result.json");
            var run=Assets.Read(path,PositionJson.Default.PositionRun);
            var a=receipt.ArgumentList;
            bool profile=mode=="profile";
            if(receipt is not { Status:"PASS", CleanupStatus:"PASS", ExecutionStatus:"SUCCEEDED", ExitCode:0,
                    RemainingProcesses:0, Processes.Length:1, InputComplete:true, OutputComplete:true, Errors.Length:0 } ||
                receipt.RootPid!=run.Pid || receipt.Processes[0].Pid!=run.Pid ||
                receipt.Processes[0].Started?.UtcDateTime!=run.StartedUtc ||
                !processes.Add((run.Pid,run.StartedUtc)) || run.BinarySha256!=proof.BinarySha256 ||
                Pin(receipt.Executable)!=proof.BinarySha256 || run.Device!=proof.Device || run.Inputs!=proof.Inputs ||
                run.MaximumTokens!=proof.MaximumTokens || run.PeakBytes is 0 or >LaptopBudget ||
                run.Mode!=mode || run.ParentCursorSha256!=cursor || run.AdditionalSha256!=NewSnliSha ||
                !run.ExperimentalOnly || run.QualityAccepted || a.Length!=13 || a[0]!=(gated?"v5-gated":"v5-consistency") ||
                a[1]!=mode || !SamePath(a[2],frozen) || !SamePath(a[3],Old("dev.jsonl")) ||
                !SamePath(a[4],source) || a[5]!=cursor || !SamePath(a[6],output) ||
                a[7]!=(mode=="train"?FinalStep.ToString():"0") || (profile?a[8]!="-":!SamePath(a[8],profilePath)) ||
                a[9]!=(profile?"-":profileSha) || run.ProfileSha256!=a[9] || a[10]!=proof.Device.Uuid)
                throw new InvalidDataException($"Process identity or arguments differ for {label}.");
            if(run.Consistency is { } stats)
            {
                if(gated ? stats.Gate is not {Enabled:>=0,Disabled:>=0} gate ||
                    gate.Enabled>stats.Groups || gate.Disabled!=stats.Groups-gate.Enabled ||
                    (gate.Enabled==0 && stats.WeightedPenalty!=0) : stats.Gate!=null)
                    throw new InvalidDataException($"Gate denominator differs for {label}.");
            }
            return (run,Pin(path));
        }
        if(Verify("profile","profile",fork,Current("profile-data"),ForkCursor).Hash!=profileSha)
            throw new InvalidDataException("Changed GPU profile.");
        var (trained,trainHash)=Verify("train","train",fork,checkpoint,ForkCursor);
        if(trained is not { InitialUpdates:ForkStep, LogicalRows:5442, ExpandedRows:8592, Tokens:1443836,
                CursorSha256.Length:64, Evaluation:null, MeanLoss:>=0, SaveSeconds:>0, ComputeSeconds:>0,
                Consistency:{Groups:630,Forwards:3780,Tokens:>0,Seconds:>0,MeanDivergence:>=0,WeightedPenalty:>=0} } ||
            trained.Progress!=control.Progress || trained.CursorSha256==pair.CursorSha256 ||
            trained.Consistency.Seconds>=trained.ComputeSeconds || trained.Consistency.Tokens>trained.Tokens ||
            trained.StartedUtc<=proof.StartedUtc)
            throw new InvalidDataException("Exposure, consistency overhead or terminal clocks differ.");
        var cursorPath=Data.Within(checkpoint,"cursor.json");
        var cpPath=Data.Within(checkpoint,"checkpoint.json");
        var saved=Assets.Read(cursorPath,ExperimentJson.Default.BiasCheckpoint);
        var cp=Assets.Read(cpPath,TrainerJson.Default.CheckpointReceipt);
        Console.WriteLine("Checking consistency checkpoint and both optimizer moments.");
        if(Pin(cursorPath)!=trained.CursorSha256 || saved.ProfileSha256!=profileSha ||
            saved.Progress!=trained.Progress || Pin(cpPath)!=saved.CheckpointSha256 ||
            cp.SchemaVersion!=1 || cp.RunId!=branch || cp.CompletedUpdates!=FinalStep ||
            cp.Inputs!=trained.Inputs || cp.CorpusScheduleSha256!=ProgressDigest(trained.Progress) ||
            Pin(Data.Within(checkpoint,"weights.safetensors"))!=cp.WeightsSha256 ||
            Pin(Data.Within(checkpoint,"moments.safetensors"))!=cp.MomentsSha256)
            throw new InvalidDataException("Checkpoint or optimizer mismatch.");
        var (readback,readHash)=Verify("readback","evaluate",checkpoint,Current("readback-data"),trained.CursorSha256);
        if(readback.StartedUtc<=trained.StartedUtc || readback.CursorSha256!=trained.CursorSha256)
            throw new InvalidDataException("Independent readback missing.");

        PositionEvaluation Validate(PositionRun run)
        {
            if(run is not { Mode:"evaluate", InitialUpdates:FinalStep, Tokens:0, LogicalRows:0, ExpandedRows:0,
                MeanLoss:null, Consistency:null, Evaluation:{ Fixed:{Rows:64,Families:10}, Additional:{Rows:64,Families:64},
                Massive:{Source:"AmazonScience/massive",Rows:64,Rotations:64},BoolQ.Predictions.Length:BoolQRows,
                BoolQ.Pairs.Length:6 } } || run.Progress!=trained.Progress || run.ParentCursorSha256!=run.CursorSha256)
                throw new InvalidDataException("Incorrect evaluation progress or denominator.");
            var e=run.Evaluation;
            foreach(var s in new[]{e.Fixed,e.Additional})
            {
                budget.Check();
                if(s is not { Forwards:384, AllPositions.Length:4, OriginalPositions.Length:4, CorrectByOrder.Length:6,
                    CorrectByTargetPosition.Length:3, Original:{Rows:64,Rotations:64,Source:SnliSource},
                    FamilyMacroAccuracy:>=0 and <=1, OneIdentity:>=0, OnePosition:>=0, OneIdentityCorrect:>=0 } ||
                    s.Original.Families!=s.Families || s.AllPositions.Sum()!=384 || s.OriginalPositions.Sum()!=64 ||
                    s.OriginalPositions.Any(n=>n<0) || s.AllPositions.Any(n=>n<0) ||
                    !s.TotalByTargetPosition.SequenceEqual([128,128,128]) || s.CorrectByOrder[0]!=s.Original.TopMatches ||
                    s.CorrectByOrder.Any(n=>n is <0 or >64) || s.CorrectByTargetPosition.Any(n=>n is <0 or >128) ||
                    s.CorrectByOrder.Sum()!=s.CorrectByTargetPosition.Sum() || s.OneIdentity+s.OnePosition>64 ||
                    s.OneIdentityCorrect>s.OneIdentity || s.OneIdentityCorrect>s.CorrectByOrder.Min())
                    throw new InvalidDataException("SNLI position counters disagree.");
            }
            for(int i=0;i<dev.Length;i++)
            {
                var p=e.BoolQ.Predictions[i];
                if(ObserveBoolean(dev[i],_=>new(p.CrossEntropy,[p.PFalse,p.PTrue]),budget)!=p)
                    throw new InvalidDataException($"Unexpected BoolQ prediction at {i}.");
                if((i+1)%256==0 || i==dev.Length-1) Console.WriteLine($"Verified BoolQ pid={run.Pid} {i+1}/{dev.Length}");
            }
            if(e.BoolQ.Pairs.Count(p=>p.Positive.Prediction==true && p.Negative.Prediction==false)!=e.BoolQ.PairsCorrect)
                throw new InvalidDataException("Contrast pair count differs.");
            return e;
        }
        var left=Validate(controlRead);
        var right=Validate(readback);
        var paired=ComparePredictions(left.BoolQ.Predictions,right.BoolQ.Predictions,budget);
        if(left.Fixed.SampleSha256!=right.Fixed.SampleSha256 || left.Additional.SampleSha256!=right.Additional.SampleSha256 ||
            left.Fixed.SampleSha256==left.Additional.SampleSha256 || paired.First!=left.BoolQ.Metrics ||
            paired.Second!=right.BoolQ.Metrics || paired.SampleSha256!=left.BoolQ.SampleSha256 ||
            paired.SampleSha256!=right.BoolQ.SampleSha256)
            throw new InvalidDataException("Evaluation cohorts or recomputed metrics differ.");
        var result=new ConsistencyComparison(gated?"PASS_MATCHED_PRIVATE_GATED":"PASS_MATCHED_PRIVATE_CONSISTENCY",controlHash,pair.TrainingSha256,
            controlEvalHash,trained.BinarySha256,profileSha,trainHash,readHash,ForkCursor,trained.CursorSha256,
            saved.CheckpointSha256,cp.WeightsSha256,cp.MomentsSha256,NewSnliSha,trained.Progress,trained.LogicalRows,
            trained.ExpandedRows,trained.Tokens,trained.Consistency,control.ComputeSeconds,trained.ComputeSeconds,
            trained.ComputeSeconds/control.ComputeSeconds,control.MeanLoss.Value,trained.MeanLoss.Value,left.Fixed,
            right.Fixed,left.Additional,right.Additional,left.Massive,right.Massive,paired,left.BoolQ.PairsCorrect,right.BoolQ.PairsCorrect);
        Data.WriteNew(Data.Within(Path.GetDirectoryName(destination)!,Path.GetFileName(destination)),result,
            ConsistencyAuditJson.Default.ConsistencyComparison);
        Console.WriteLine($"{result.Status} SHA={Pin(destination)}");
        return 0;
    }
}
