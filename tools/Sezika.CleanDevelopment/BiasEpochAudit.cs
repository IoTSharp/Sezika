using System.Text.Json.Serialization;
using Sezika.Tooling;

namespace Sezika.RepositoryTrainer;

internal sealed record EpochSource(string CheckpointDirectory,string TrainingExecution,string EvaluationExecution);
internal sealed record EpochTrace(string TrainingExecutionSha256,string EvaluationExecutionSha256,
    string CursorSha256,string WeightsSha256,string MomentsSha256,string CheckpointSha256,
    string EvaluationSha256,BiasProgress Progress,int TrainPid,int EvaluationPid,int Tokens,
    double ComputeSeconds,double SaveSeconds,double TrainWallSeconds,double EvaluationWallSeconds,
    BooleanMetrics Development,int ChoiceCorrect,int ChangedChoice);
internal sealed record EpochAudit(string Status,string SourceListSha256,InputIdentity Inputs,string ProfileSha256,
    EpochTrace[] Trace,int TrainingTokens,double TrainingSeconds,double TokensPerSecond,
    double SaveSeconds,double SuccessfulProcessSeconds,bool ExperimentalOnly=true,bool QualityAccepted=false);

[JsonSerializable(typeof(EpochSource[]))]
[JsonSerializable(typeof(EpochAudit))]
internal partial class EpochJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // Verify original launch receipts even if checkpoint files were later archived on another volume.
    internal static int AuditBias(string[] args)
    {
        if(args.Length!=7 || !int.TryParse(args[5],out int seconds) || seconds is <1 or >1800)
            throw new ArgumentException("v5-audit frozen-root source-list source-sha new-output seconds cancel");
        using var budget=new RunBudget(seconds,args[6]);
        string Pin(string path)=>Data.FileHash(Data.Within(Path.GetDirectoryName(Path.GetFullPath(path))!,
            Path.GetFileName(path)),budget);
        if(Pin(args[2])!=args[3] || Path.Exists(args[4])) throw new InvalidDataException("Audit identity or destination.");
        var sources=Assets.Read(args[2],EpochJson.Default.EpochSourceArray,65536);
        int[] stops=[16,64,128,768,1536,FinalStep];
        if(sources.Length!=1 && sources.Length!=stops.Length) throw new InvalidDataException("Expected tiny or full trace.");
        string root=Path.GetFullPath(args[1]);
        var profile=Data.Within(root,"p4-data/result.json");
        var exe=Data.Within(root,"pilot4-out/Sezika.CleanDevelopment.exe");
        if(Pin(profile)!=FrozenProfile || Pin(exe)!=FrozenExe) throw new InvalidDataException("Training origin changed.");
        var proof=Assets.Read(profile,ExperimentJson.Default.BiasResult);
        var rows=BiasRows.Load(Data.Within(root,"rows.jsonl"),BiasPackage,budget);
        var stream=BiasSchedule.Build(rows,"sqrt",budget);
        var dev=rows.Where(r=>r.Split=="development" && r.Source!.Dataset==BiasRows.BoolQ).ToArray();
        if(proof.Inputs.OrderSha256!=Data.Hash(string.Join("\n",stream.Select(s=>s.Row.RecordId))) || dev.Length!=913)
            throw new InvalidDataException("Order or cohort differs.");
        string previous="-",previousDirectory="-";
        var trace=new List<EpochTrace>();
        for(int i=0;i<sources.Length;i++)
        {
            budget.Check();
            int step=stops[i],from=i==0?0:stops[i-1];
            Console.WriteLine($"Checking {from} -> {step}, receipt pair {i+1}/{sources.Length}");
            var source=sources[i];
            var directory=source.CheckpointDirectory;
            var cursorPath=Data.Within(directory,"cursor.json");
            var cpPath=Data.Within(directory,"checkpoint.json");
            var cursor=Assets.Read(cursorPath,ExperimentJson.Default.BiasCheckpoint);
            var cp=Assets.Read(cpPath,TrainerJson.Default.CheckpointReceipt);
            string cursorSha=Pin(cursorPath);
            var progress=ProgressAt(stream,8,step,budget);
            if(cursor.Progress!=progress || cursor.ProfileSha256!=FrozenProfile || cursor.CheckpointSha256!=Pin(cpPath) ||
                cp.SchemaVersion!=1 || cp.RunId!="bias-v5-17-sqrt-b8" || cp.Inputs!=proof.Inputs ||
                cp.CompletedUpdates!=step || cp.CorpusScheduleSha256!=ProgressDigest(progress) ||
                Pin(Data.Within(directory,"weights.safetensors"))!=cp.WeightsSha256 ||
                Pin(Data.Within(directory,"moments.safetensors"))!=cp.MomentsSha256)
                throw new InvalidDataException($"Damaged checkpoint or schedule at step {step}.");
            (ExecutionResult Execution,BiasResult Report,string Sha) Read(string receipt,bool train)
            {
                string receiptSha=Pin(receipt);
                var e=Assets.Read(receipt,ExecutionJsonContext.Default.ExecutionResult);
                var a=e.ArgumentList;
                if(e is not {Status:"PASS",CleanupStatus:"PASS",ExecutionStatus:"SUCCEEDED",Processes.Length:1,
                    RemainingProcesses:0,ExitCode:0,InputComplete:true,OutputComplete:true,Errors.Length:0} ||
                    Path.GetFullPath(e.Executable)!=exe || a.Length!=15 || a[0]!="v5" ||
                    a[1]!=(train?"train":"evaluate") || a[2]!="sqrt" || a[3]!="8" || a[6]!=proof.Device.Uuid ||
                    a[8]!=(train?step.ToString():"0") || a[10]!=FrozenProfile ||
                    a[12]!=(train?previous:cursorSha) || (a[11]=="-"?"-":Path.GetFullPath(a[11]))!=previousDirectory ||
                    Pin(receipt)!=receiptSha)
                    throw new InvalidDataException($"Broken process chain {receipt}.");
                if(train) previousDirectory=Path.GetFullPath(a[7]);
                var path=Data.Within(train?directory:a[7],"result.json");
                var r=Assets.Read(path,ExperimentJson.Default.BiasResult);
                if(r is not { Arm:"sqrt",BatchSize:8,ExperimentalOnly:true,QualityAccepted:false,Calibrated:false } ||
                    r.CursorSha256!=cursorSha || r.Mode!=a[1] || r.Device!=proof.Device || r.BinarySha256!=FrozenExe ||
                    r.Inputs!=proof.Inputs || r.Progress!=progress || r.MaximumTokens!=proof.MaximumTokens ||
                    e.RootPid!=r.Pid || e.Processes[0].Pid!=r.Pid || e.Processes[0].Started?.UtcDateTime!=r.StartedUtc ||
                    r.InitialUpdates!=(train?from:step) || r.PeakBytes is 0 or >LaptopBudget)
                    throw new InvalidDataException($"Report identity differs at step {step}.");
                return (e,r,receiptSha);
            }
            var train=Read(source.TrainingExecution,true);
            var eval=Read(source.EvaluationExecution,false);
            CheckActions(train.Report,eval.Report);
            var diagnosis=eval.Report.BoolQ!;
            for(int j=0;j<dev.Length;j++)
            {
                budget.Check();
                var p=diagnosis.Predictions[j];
                if(p!=ObserveBoolean(dev[j],_=>new(p.CrossEntropy,[p.PFalse,p.PTrue]),budget))
                    throw new InvalidDataException("Development ID, target or prediction changed.");
            }
            if(MeasureBoolean(diagnosis.Predictions,budget)!=diagnosis.Metrics)
                throw new InvalidDataException("Development metrics differ.");
            var evalSha=Pin(Data.Within(eval.Execution.ArgumentList[7],"result.json"));
            if(step==128 && evalSha!=Frozen128) throw new InvalidDataException("Missing frozen anchor.");
            trace.Add(new(train.Sha,eval.Sha,cursorSha,cp.WeightsSha256,cp.MomentsSha256,cursor.CheckpointSha256,
                evalSha,progress,train.Report.Pid,eval.Report.Pid,train.Report.Tokens,train.Report.ComputeSeconds,
                train.Report.SaveSeconds,train.Execution.ElapsedSeconds,eval.Execution.ElapsedSeconds,diagnosis.Metrics,
                eval.Report.Choices.Sum(c=>c.TopMatches),eval.Report.Choices.Sum(c=>c.ChangedCandidate)));
            previous=cursorSha;
        }
        if(sources.Length==stops.Length) CheckEndpoint(trace[^1].Progress);
        var elapsed=trace.Sum(x=>x.ComputeSeconds);
        var tokens=trace.Sum(x=>x.Tokens);
        var report=new EpochAudit(sources.Length==1?"TINY_ONLY":"PASS_PRIVATE_SIX_SOURCE_EPOCH",
            args[3],proof.Inputs,FrozenProfile,trace.ToArray(),tokens,elapsed,tokens/elapsed,trace.Sum(x=>x.SaveSeconds),
            trace.Sum(x=>x.TrainWallSeconds+x.EvaluationWallSeconds));
        var pathOut=Path.GetFullPath(args[4]);
        Data.WriteNew(Data.Within(Path.GetDirectoryName(pathOut)!,Path.GetFileName(pathOut)),report,EpochJson.Default.EpochAudit);
        Console.WriteLine($"{report.Status} tokens={tokens} tokens/s={tokens/elapsed:F2} SHA={Pin(pathOut)}");
        return 0;
    }
}
