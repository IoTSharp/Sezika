using System.Text.Json.Serialization;
using Sezika.Tooling;

namespace Sezika.RepositoryTrainer;

internal sealed record PositionComparison(string Status,string TrainerSha256,string ProfileSha256,
    string TrainingSha256,string ReferenceSha256,string ExperimentalSha256,string CheckpointSha256,
    string CursorSha256,string WeightsSha256,string MomentsSha256,int LogicalRows,int ExpandedRows,int Tokens,
    PositionMetrics ReferenceFixed,PositionMetrics ExperimentalFixed,PositionMetrics ReferenceAdditional,
    PositionMetrics ExperimentalAdditional,DiagnosticGroup ReferenceMassive,DiagnosticGroup ExperimentalMassive,
    ComparedSample BoolQ,int OriginalPairs,int ExperimentalPairs,bool QualityAccepted=false);

[JsonSerializable(typeof(PositionComparison))]
internal partial class PositionAuditJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    internal static int AuditPosition(string[] args)
    {
        if(args.Length!=8 || !int.TryParse(args[6],out int seconds) || seconds is <1 or >900)
            throw new ArgumentException("position-audit log-root checkpoint frozen-evaluation evaluation-sha new-report seconds cancel");
        using var budget=new RunBudget(seconds,args[7]);
        string root=Path.GetFullPath(args[1]),cpDir=Path.GetFullPath(args[2]);
        string FileAt(string file)=>Data.Within(root,file);
        string Pin(string path)=>Data.FileHash(path,budget);
        var proof=FileAt("profile-data/result.json");
        var profile=Assets.Read(proof,PositionJson.Default.PositionRun);
        var profileSha=Pin(proof);
        if(profile is not {Mode:"profile",ParentCursorSha256:ForkCursor,AdditionalSha256:NewSnliSha,
            InitialUpdates:ForkStep,Progress.Updates:ForkStep+2} || Pin(FileAt("dev.jsonl"))!=NewSnliSha ||
            args[4]!="547ed8230318bf92ee6388d9bf2666166d65f039c3feb94e1173959ada8f28da" ||
            Pin(args[3])!=args[4]) throw new InvalidDataException("Wrong parent, profile or cohort.");
        var original=Assets.Read(args[3],ExperimentJson.Default.BiasResult);
        var identities=new HashSet<(int Pid,DateTime Started)>();
        (PositionRun Result,string Sha) Read(string label,string mode,string source,string parent)
        {
            var receipt=Assets.Read(FileAt(label+".result.json"),ExecutionJsonContext.Default.ExecutionResult);
            var path=Data.Within(source,"result.json");
            var run=Assets.Read(path,PositionJson.Default.PositionRun);
            if(receipt is not {Status:"PASS",CleanupStatus:"PASS",ExecutionStatus:"SUCCEEDED",ExitCode:0,
                    RemainingProcesses:0,Processes.Length:1,InputComplete:true,OutputComplete:true,Errors.Length:0} ||
                receipt.RootPid!=run.Pid || receipt.Processes[0].Pid!=run.Pid ||
                receipt.Processes[0].Started?.UtcDateTime!=run.StartedUtc || !identities.Add((run.Pid,run.StartedUtc)) ||
                run.Mode!=mode || run.ParentCursorSha256!=parent || run.ProfileSha256!=profileSha ||
                run.BinarySha256!=profile.BinarySha256 || Pin(receipt.Executable)!=profile.BinarySha256 ||
                run.Inputs!=profile.Inputs || run.Device!=profile.Device || run.AdditionalSha256!=NewSnliSha ||
                run.Progress!=original.Progress || !run.ExperimentalOnly || run.QualityAccepted ||
                receipt.ArgumentList is not ["v5-position",_,_,_,_,_,_,_,_,_,_,_,_] ||
                receipt.ArgumentList[1]!=mode || receipt.ArgumentList[5]!=parent ||
                Path.GetFullPath(receipt.ArgumentList[6])!=Path.GetFullPath(source) ||
                receipt.ArgumentList[9]!=profileSha || run.PeakBytes is 0 or >LaptopBudget)
                throw new InvalidDataException("Run, execution or provenance mismatch: "+label);
            return (run,Pin(path));
        }

        var (trained,trainSha)=Read("all6","train",cpDir,ForkCursor);
        CheckEndpoint(trained.Progress);
        if(trained is not { LogicalRows:5442, ExpandedRows:8592, InitialUpdates:ForkStep,
            CursorSha256.Length:64, Tokens:>0, MeanLoss:not null, Evaluation:null })
            throw new InvalidDataException("Position training did not reach the full endpoint.");
        var cursorFile=Data.Within(cpDir,"cursor.json");
        var cpFile=Data.Within(cpDir,"checkpoint.json");
        var cursor=Assets.Read(cursorFile,ExperimentJson.Default.BiasCheckpoint);
        var cp=Assets.Read(cpFile,TrainerJson.Default.CheckpointReceipt);
        if(Pin(cursorFile)!=trained.CursorSha256 || cursor.ProfileSha256!=profileSha ||
            cursor.Progress!=trained.Progress || Pin(cpFile)!=cursor.CheckpointSha256 ||
            cp.RunId!=PositionRunId || cp.CompletedUpdates!=FinalStep || cp.Inputs!=trained.Inputs ||
            cp.CorpusScheduleSha256!=ProgressDigest(trained.Progress) ||
            Pin(Data.Within(cpDir,"weights.safetensors"))!=cp.WeightsSha256 ||
            Pin(Data.Within(cpDir,"moments.safetensors"))!=cp.MomentsSha256)
            throw new InvalidDataException("Position checkpoint differs.");
        var (reference,referenceSha)=Read("control","baseline",FileAt("control-data"),ReferenceCursor);
        var (branch,branchSha)=Read("readback","evaluate",FileAt("readback-data"),trained.CursorSha256);
        PositionEvaluation Validate(PositionRun report)
        {
            if(report is not {InitialUpdates:FinalStep,Tokens:0,LogicalRows:0,ExpandedRows:0,MeanLoss:null,
                Evaluation:{Fixed:{Rows:64,Families:10},Additional:{Rows:64,Families:64},Massive.Rows:64,
                    BoolQ.Predictions.Length:913,BoolQ.Pairs.Length:6}} || report.CursorSha256!=report.ParentCursorSha256)
                throw new InvalidDataException("Evaluation or denominator mismatch.");
            var eval=report.Evaluation;
            foreach(var s in new[]{eval.Fixed,eval.Additional})
            {
                budget.Check();
                if(s.Forwards!=384 || s.AllPositions.Length!=4 || s.AllPositions.Sum()!=384 ||
                    !s.TotalByTargetPosition.SequenceEqual([128,128,128]) || s.CorrectByOrder.Length!=6 ||
                    s.CorrectByOrder[0]!=s.Original.TopMatches || s.CorrectByOrder.Sum()!=s.CorrectByTargetPosition.Sum() ||
                    s.OnePosition+s.OneIdentity>64 || s.OneIdentityCorrect>s.OneIdentity)
                    throw new InvalidDataException("Incomplete position results.");
            }
            return eval;
        }
        var left=Validate(reference);
        var right=Validate(branch);
        if(original.CursorSha256!=ReferenceCursor || original.BinarySha256!=FrozenExe ||
            original.BoolQ!.Metrics!=left.BoolQ.Metrics || !original.BoolQ.Predictions.SequenceEqual(left.BoolQ.Predictions) ||
            original.Choices.Single(x=>x.Source==SnliSource)!=left.Fixed.Original ||
            original.Choices.Single(x=>x.Source==left.Massive.Source)!=left.Massive ||
            !left.Fixed.AllPositions.SequenceEqual([0,0,384,0]) ||
            left.Fixed.SampleSha256!=right.Fixed.SampleSha256 || left.Additional.SampleSha256!=right.Additional.SampleSha256 ||
            left.Fixed.SampleSha256==left.Additional.SampleSha256 || branch.StartedUtc<=trained.StartedUtc)
            throw new InvalidDataException("Original endpoint or matching evaluation did not reproduce.");
        var paired=ComparePredictions(left.BoolQ.Predictions,right.BoolQ.Predictions,budget);
        if(paired.First!=left.BoolQ.Metrics || paired.Second!=right.BoolQ.Metrics ||
            paired.SampleSha256!=left.BoolQ.SampleSha256 || paired.SampleSha256!=right.BoolQ.SampleSha256)
            throw new InvalidDataException("BoolQ predictions disagree.");
        var result=new PositionComparison("PASS_MATCHED_PRIVATE_EXPERIMENT",trained.BinarySha256,profileSha,
            trainSha,referenceSha,branchSha,cursor.CheckpointSha256,trained.CursorSha256,cp.WeightsSha256,
            cp.MomentsSha256,trained.LogicalRows,trained.ExpandedRows,trained.Tokens,left.Fixed,right.Fixed,
            left.Additional,right.Additional,left.Massive,right.Massive,paired,left.BoolQ.PairsCorrect,right.BoolQ.PairsCorrect);
        string destination=Path.GetFullPath(args[5]);
        Data.WriteNew(Data.Within(Path.GetDirectoryName(destination)!,Path.GetFileName(destination)),result,
            PositionAuditJson.Default.PositionComparison);
        Console.WriteLine($"{result.Status} SHA={Pin(destination)}");
        return 0;
    }
}
