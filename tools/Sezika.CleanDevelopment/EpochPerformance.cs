using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;
using Sezika.Tooling;

namespace Sezika.RepositoryTrainer;

internal sealed record PerformanceStage(int From, BiasProgress Progress, string ParentCursorSha256,
    string CursorSha256, string CheckpointSha256, string WeightsSha256, string MomentsSha256,
    string TrainingExecutionSha256, string EvaluationExecutionSha256, string TrainingSha256, string EvaluationSha256,
    int TrainPid, int EvaluationPid, int LogicalRows, int ExpandedRows, int TrainingTokens,
    int PreUpdateForwards, int ExtraTokens, int DevelopmentProbes, double ComputeSeconds, double ProbeSeconds,
    double ComputeExcludingProbesSeconds, double SaveSeconds, double EvaluationSeconds, double TrainWallSeconds,
    double EvaluationWallSeconds, ulong PeakOwnedBytes, LabelTotals Development, BooleanMetrics BoolQ,
    int ContrastCorrect, int MassiveCorrect);
internal sealed record SixEpochPerformance(string Status, bool EpochComplete, int PlannedUpdates, int RemainingUpdates,
    string VerifiedSha256, string SourceListSha256, string TrainerSha256, string ProfileSha256,
    InputIdentity Inputs, CudaDeviceInfo Device, PerformanceStage[] Stages, int LogicalRows, int ExpandedRows,
    int TrainingTokens, int PreUpdateForwards, int ExtraTokens, int DevelopmentProbes,
    double ComputeSeconds, double ProbeSeconds, double ComputeExcludingProbesSeconds, double TokensPerSecond,
    double TokensPerSecondExcludingProbes, double SaveSeconds, double TrainWallSeconds, double EvaluationWallSeconds,
    double TokensPerSuccessfulProcessSecond, bool ExperimentalOnly=true, bool QualityAccepted=false,
    bool Calibrated=false, bool FormalTrainingAdmitted=false);

[JsonSerializable(typeof(SixEpochPerformance))]
internal partial class PerformanceJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // This trace is exclusively the seed-29, six-order branch of the frozen 64-step study.
    internal static int EpochPerformance(string[] args)
    {
        if (args.Length!=8 || !int.TryParse(args[6],out int seconds) || seconds is <1 or >1800)
            throw new ArgumentException("epoch-performance source-root result-root source-list list-sha output seconds cancel");
        using var budget=new RunBudget(seconds,args[7]);
        const string verifiedSha="6aa8f103039313361fd9e998c1b0815676175e9ab69021c078075128f37f7d96";
        const string run="bias-v5-labels-29-six-b8-v1";
        string Old(string name)=>Data.Within(args[1],name);
        string Pin(string path)=>Data.FileHash(path,budget);
        static bool Same(string a,string b)=>Path.GetFullPath(a)==Path.GetFullPath(b);
        static string Inside(string root,string path)=>Data.Within(root,Path.GetRelativePath(root,path));
        string output=Path.GetFullPath(args[5]);
        string list=Path.GetFullPath(args[3]);
        if (Path.Exists(output) || Pin(list)!=args[4] || Pin(Old("verified.json"))!=verifiedSha)
            throw new InvalidDataException("Expected frozen study, pinned source list and fresh output.");
        var sources=Assets.Read(list,EpochJson.Default.EpochSourceArray,65536);
        var verified=Assets.Read(Old("verified.json"),LabelEvidenceJson.Default.LabelStudyEvidence);
        var anchor=verified.Runs.Single(r=>r.Arm=="six29");
        string exe=Old("build-out/Sezika.CleanDevelopment.exe");
        string profilePath=Old("six29-profile-data/result.json");
        string tokenizerPath=Old("base/base/tokenizer/tokenizer.json");
        if (sources.Length is <1 or >8 || verified is not {Status:"PASS_PRIVATE_64_FULL",Runs.Length:8,
                ExperimentalOnly:true,QualityAccepted:false} || Pin(exe)!=verified.TrainerSha256 ||
            Pin(Old("inventory.json"))!=verified.InventorySha256 || Pin(profilePath)!=anchor.ProfileSha256 ||
            Pin(Old("base/base/encoder.safetensors"))!=IndependentModelLoader.ConvertedEncoderSha256 ||
            Pin(tokenizerPath)!=IndependentModelLoader.TokenizerSha256)
            throw new InvalidDataException("Unexpected stage count, model, trainer or input provenance.");
        var rows=BiasRows.Load(Old("rows.jsonl"),BiasPackage,budget);
        var extra=ExtraSnli(Old("previous.jsonl"),rows,budget);
        TrainingRow[][] sample=[rows.Where(x=>x.Split=="development" && x.Source!.Dataset==SnliSource).ToArray(),
            extra,ExtraSnli(Old("next.jsonl"),rows,budget,extra)];
        var dev=rows.Where(x=>x.Split=="development" && x.Source!.Dataset==BiasRows.BoolQ).ToArray();
        var stream=BiasSchedule.Build(rows,"sqrt",budget,29);
        if (dev.Length!=BoolQRows || stream.Length!=BiasRows.Train ||
            Data.Hash(string.Join("\n",stream.Select(x=>x.Row.RecordId)))!=anchor.OrderSha256)
            throw new InvalidDataException("Changed six-source order or development set.");
        CheckEndpoint(ProgressAt(stream,8,FinalStep,budget));
        var tokenizer=new TokenizerJson(tokenizerPath,budget.Token);
        var profile=Assets.Read(profilePath,ExperimentJson.Default.BiasResult);
        var expected=new InputIdentity(Data.Hash(run+"\n"+verified.TrainerSha256+"\n"+profile.Device.Uuid+
            "\nactive-mean-unicode-1e-5-1e-3-wd0.01"),BiasPackage,BiasPackage,IndependentModelLoader.ConvertedEncoderSha256,
            IndependentModelLoader.TokenizerSha256,anchor.OrderSha256,CudaFullEncoderTrainer.BackwardManifestSha256);
        var seen=new HashSet<(int,DateTime)>();
        DateTime previousStart=DateTime.MinValue;
        (ExecutionResult Process,BiasResult Report,string ReceiptSha,string ReportSha) Read(string root,
            string receipt,string mode,string? directory,string parent,string parentSha,string? cursorSha,
            int initial,BiasProgress progress)
        {
            budget.Check();
            bool profiling=mode=="profile", training=mode=="train";
            string path=Inside(root,receipt);
            string receiptSha=Pin(path);
            var e=Assets.Read(path,ExecutionJsonContext.Default.ExecutionResult);
            var a=e.ArgumentList;
            if (e is not {Status:"PASS",CleanupStatus:"PASS",ExecutionStatus:"SUCCEEDED",RemainingProcesses:0,
                    ExitCode:0,Processes.Length:1,InputComplete:true,OutputComplete:true,OutputLimitExceeded:false,
                    Errors.Length:0,ElapsedSeconds:>0,StandardOutputBytes:>0 and <=1048576} ||
                !Same(e.Executable,exe) || a.Length!=19 || a[0]!="v5-labels" || a[1]!=mode || a[2]!="sqrt" || a[3]!="8" ||
                !Same(a[4],Old("rows.jsonl")) || !Same(a[5],Old("base/base")) || a[6]!=profile.Device.Uuid ||
                (directory!=null && !Same(a[7],directory)) || a[8]!=(training?progress.Updates.ToString():"0") ||
                (profiling?a[9]!="-":!Same(a[9],profilePath)) || a[10]!=(profiling?"-":anchor.ProfileSha256) ||
                (parent=="-"?a[11]!="-":!Same(a[11],parent)) || a[12]!=parentSha ||
                !int.TryParse(a[13],out int limit) || limit is <1 or >14400 ||
                a[15]!="29" || a[16]!="six" || !Same(a[17],Old("previous.jsonl")) || !Same(a[18],Old("next.jsonl")))
                throw new InvalidDataException($"Broken {mode} process chain at {progress.Updates}.");
            string reportPath=Data.Within(Inside(root,a[7]),"result.json");
            string log=Data.Within(Inside(root,e.OutputDirectory),"stdout.bin");
            string reportSha=Pin(reportPath);
            var r=Assets.Read(reportPath,ExperimentJson.Default.BiasResult,8388608);
            if (r is not {Arm:"sqrt",BatchSize:8,ExperimentalOnly:true,QualityAccepted:false,Calibrated:false,
                    PeakBytes:>0 and <=LaptopBudget,ComputeSeconds:>0,Labels:{Seed:29,Recipe:"six",Factors:null,
                        PreviousSha256:NewSnliSha,NextSha256:NextSnliSha}} ||
                r.Mode!=mode || r.BinarySha256!=verified.TrainerSha256 || r.Device!=profile.Device || r.Inputs!=expected ||
                r.MaximumTokens!=profile.MaximumTokens || r.MaximumTested!=(profiling?r.MaximumTokens:0) ||
                r.InitialUpdates!=initial || r.Progress!=progress || r.CursorSha256!=cursorSha ||
                e.RootPid!=r.Pid || e.Processes[0].Pid!=r.Pid || e.Processes[0].Started?.UtcDateTime!=r.StartedUtc ||
                !seen.Add((r.Pid,r.StartedUtc)) || r.StartedUtc<=previousStart ||
                r.ComputeSeconds+r.SaveSeconds>e.ElapsedSeconds+1 || new FileInfo(log).Length!=e.StandardOutputBytes ||
                File.ReadAllLines(log).LastOrDefault()?.EndsWith(" sha="+reportSha,StringComparison.Ordinal)!=true ||
                Pin(path)!=receiptSha || Pin(reportPath)!=reportSha)
                throw new InvalidDataException($"Mismatched {mode} report, receipt or output SHA at {progress.Updates}.");
            previousStart=r.StartedUtc;
            return (e,r,receiptSha,reportSha);
        }
        var proof=Read(args[1],Old("six29-profile.result.json"),"profile",Old("six29-profile-data"),"-","-",null,
            0,ProgressAt(stream,8,2,budget));
        if (proof.ReceiptSha!="7ae99d6587cae966f8480889c53a5caa5fef1b33269aa807893750eb14be05b0" ||
            proof.ReportSha!=anchor.ProfileSha256 || profile.MaximumTokens is <2 or >BiasLimit)
            throw new InvalidDataException("Profile differs from the frozen branch.");
        var stages=new List<PerformanceStage>(sources.Length);
        string previous="-",parentDirectory="-";
        var before=ProgressAt(stream,8,0,budget);
        ModernBertConfig? config=null;
        for (int index=0;index<sources.Length;index++)
        {
            budget.Check();
            var source=sources[index];
            string root=index==0?args[1]:args[2];
            string directory=Inside(root,source.CheckpointDirectory);
            string FileAt(string name)=>Data.Within(directory,name);
            string cursorSha=Pin(FileAt("cursor.json"));
            var cursor=Assets.Read(FileAt("cursor.json"),ExperimentJson.Default.BiasCheckpoint);
            var cp=Assets.Read(FileAt("checkpoint.json"),TrainerJson.Default.CheckpointReceipt);
            int step=cursor.Progress.Updates;
            if (step<=before.Updates || step>FinalStep || (index==0 && step!=64))
                throw new InvalidDataException("Expected a continuous chain starting at 0 -> 64.");
            Console.WriteLine($"Verifying six29 stage {index+1}/{sources.Length}: {before.Updates} -> {step}.");
            var progress=ProgressAt(stream,8,step,budget);
            config??=cp.Config;
            progress.Heads.Validate(step);
            if (cursor.ProfileSha256!=anchor.ProfileSha256 || cursor.Progress!=progress ||
                Pin(FileAt("checkpoint.json"))!=cursor.CheckpointSha256 || cp.SchemaVersion!=1 || cp.RunId!=run ||
                cp.Inputs!=expected || cp.Config!=config || cp.CompletedUpdates!=step ||
                cp.CorpusScheduleSha256!=ProgressDigest(progress) || Pin(FileAt("weights.safetensors"))!=cp.WeightsSha256 ||
                Pin(FileAt("moments.safetensors"))!=cp.MomentsSha256 || Pin(FileAt("cursor.json"))!=cursorSha)
                throw new InvalidDataException($"Checkpoint, optimizer or head clocks differ at {step}.");
            var train=Read(root,source.TrainingExecution,"train",directory,parentDirectory,previous,cursorSha,before.Updates,progress);
            var eval=Read(root,source.EvaluationExecution,"evaluate",null,directory,cursorSha,cursorSha,step,progress);
            CheckActions(train.Report,eval.Report);
            if (index==0 && (!Same(directory,Old("six29-64-data")) || cursorSha!=anchor.CursorSha256 ||
                train.ReceiptSha!="67b6a3e4b619d5b2dc63214672656e79b8de3bddbf6dcc5fc17307f5caef3b7d" ||
                eval.ReceiptSha!="6ea9a123e05630999908a1a1f8518c9952f5803aae10d4b1e4a6ae62823c8d13" ||
                train.ReportSha!=anchor.TrainSha256 || eval.ReportSha!=anchor.EvaluationSha256 ||
                cp.WeightsSha256!=anchor.WeightsSha256 || cp.MomentsSha256!=anchor.MomentsSha256))
                throw new InvalidDataException("The 64-step seed is not the original verified run.");

            var trace=train.Report.Labels!;
            var readback=eval.Report.Labels!;
            int logical=progress.Records-before.Records, snli=progress.Snli-before.Snli;
            int tokens=0,extraTokens=0,expanded=0;
            int[] truth=new int[3];
            // Re-encode only the admitted prefix. This is a token-count audit, without model inference.
            for (int i=before.Updates;i<step;i++)
            {
                budget.Check();
                var batch=PositionBatch(stream.AsSpan(8*i,Math.Min(8,stream.Length-8*i)),budget);
                foreach (var item in batch)
                {
                    budget.Check();
                    var row=item.Row;
                    int length=Workflow.Sequence(tokenizer,row,BiasLimit,false,budget,true).Sequence.TokenIds.Length;
                    if (length>profile.MaximumTokens) throw new InvalidDataException("Sequence exceeds profile.");
                    expanded++;
                    tokens+=length;
                    if (row.Source!.Dataset!=SnliSource) continue;
                    extraTokens+=length;
                    truth[SnliClass(row.Candidates[UniqueMaximum(row.Target,3)])]++;
                }
                if ((i+1)%128==0 || i+1==step) Console.WriteLine($"Token audit {i+1}/{step} tokens={tokens}.");
            }
            var matrix=trace.PreUpdate;
            if (expanded!=logical+5*snli || tokens!=train.Report.Tokens || extraTokens!=trace.ExtraTokens ||
                matrix is not {Truth.Length:3,Votes.Length:3,Consensus.Length:3} || matrix.Rows!=snli ||
                readback.PreUpdate.Rows!=0 || readback.ExtraTokens!=0 || readback.Points.Length!=1 ||
                readback.Points[0].Updates!=step || trace.ProbeSeconds<=0 || trace.ProbeSeconds>=train.Report.ComputeSeconds ||
                eval.Report.SaveSeconds!=0 || readback.ProbeSeconds<=0 || readback.ProbeSeconds>eval.Report.ComputeSeconds)
                throw new InvalidDataException("Wrong exposure, probe or timing denominator.");
            for (int i=0;i<3;i++)
            {
                budget.Check();
                if (matrix.Truth[i]*6!=truth[i] || matrix.Votes[i].Length!=4 || matrix.Consensus[i].Length!=4 ||
                    matrix.Votes[i].Any(v=>v<0) || matrix.Consensus[i].Any(v=>v<0) ||
                    matrix.Votes[i].Sum()!=truth[i] || matrix.Consensus[i].Sum()!=matrix.Truth[i])
                    throw new InvalidDataException("Invalid SNLI pre-update matrix.");
            }
            var probes=new[]{1,16,64,128,step}.Where(x=>x>before.Updates && x<=step).Distinct();
            if (!trace.Points.Select(p=>p.Updates).SequenceEqual(probes))
                throw new InvalidDataException("Development probe coverage differs.");
            var final=Aggregate(readback.Points[0],sample,budget);
            if (Aggregate(trace.Points[^1],sample,budget).PointSha256!=final.PointSha256 ||
                readback.Points[0].Fixed.Errors.Positions.Original!=eval.Report.Choices.Single(x=>x.Source==SnliSource))
                throw new InvalidDataException("Independent SNLI endpoint differs.");
            var boolean=eval.Report.BoolQ!;
            if (boolean.Pairs.Length!=6) throw new InvalidDataException("Wrong contrast count.");
            var predictions=boolean.Predictions.Concat(boolean.Pairs.SelectMany(p=>new[]{p.Positive,p.Negative})).ToArray();
            int replayed=0;
            var recomputed=BooleanDevelopment(dev,_=>
            {
                var p=predictions[replayed++];
                return new(p.CrossEntropy,[p.PFalse,p.PTrue]);
            },budget);
            if (replayed!=predictions.Length || !recomputed.Predictions.SequenceEqual(boolean.Predictions) ||
                !recomputed.Pairs.SequenceEqual(boolean.Pairs) || recomputed.Metrics!=boolean.Metrics ||
                recomputed.SampleSha256!=boolean.SampleSha256 || recomputed.PairsCorrect!=boolean.PairsCorrect ||
                recomputed.PairsReversed!=boolean.PairsReversed || recomputed.PairsFlipped!=boolean.PairsFlipped)
                throw new InvalidDataException("Independent BoolQ identities or metrics differ.");
            stages.Add(new(before.Updates,progress,previous,cursorSha,cursor.CheckpointSha256,cp.WeightsSha256,
                cp.MomentsSha256,train.ReceiptSha,eval.ReceiptSha,train.ReportSha,eval.ReportSha,
                train.Report.Pid,eval.Report.Pid,logical,expanded,tokens,6*snli,extraTokens,trace.Points.Length,
                train.Report.ComputeSeconds,trace.ProbeSeconds,train.Report.ComputeSeconds-trace.ProbeSeconds,
                train.Report.SaveSeconds,eval.Report.ComputeSeconds,train.Process.ElapsedSeconds,eval.Process.ElapsedSeconds,
                train.Report.PeakBytes,final,boolean.Metrics,boolean.PairsCorrect,
                eval.Report.Choices.Single(x=>x.Source=="AmazonScience/massive").TopMatches));
            before=progress;
            previous=cursorSha;
            parentDirectory=directory;
        }
        bool complete=before.Updates==FinalStep;
        if (complete) CheckEndpoint(before);
        if (Pin(list)!=args[4] || Pin(Old("verified.json"))!=verifiedSha || Pin(exe)!=verified.TrainerSha256 ||
            Pin(profilePath)!=anchor.ProfileSha256) throw new InvalidDataException("Frozen inputs changed.");
        int total=stages.Sum(s=>s.TrainingTokens);
        double compute=stages.Sum(s=>s.ComputeSeconds), probe=stages.Sum(s=>s.ProbeSeconds);
        double trainWall=stages.Sum(s=>s.TrainWallSeconds), evalWall=stages.Sum(s=>s.EvaluationWallSeconds);
        // ProbeSeconds times only held-out development points. Pre-update training forwards
        // remain in both compute denominators. They do not add supervised tokens to the numerator.
        var report=new SixEpochPerformance(complete?"PASS_PRIVATE_SIX29_EPOCH":"PASS_PRIVATE_SIX29_PARTIAL",
            complete,FinalStep,FinalStep-before.Updates,verifiedSha,args[4],verified.TrainerSha256,anchor.ProfileSha256,
            expected,profile.Device,stages.ToArray(),before.Records,stages.Sum(s=>s.ExpandedRows),total,
            stages.Sum(s=>s.PreUpdateForwards),stages.Sum(s=>s.ExtraTokens),stages.Sum(s=>s.DevelopmentProbes),
            compute,probe,compute-probe,total/compute,total/(compute-probe),stages.Sum(s=>s.SaveSeconds),
            trainWall,evalWall,total/(trainWall+evalWall));
        Data.WriteNew(Data.Within(Path.GetDirectoryName(output)!,Path.GetFileName(output)),report,
            PerformanceJson.Default.SixEpochPerformance);
        Console.WriteLine($"{report.Status} updates={before.Updates}/{FinalStep} tokens={total} SHA={Pin(output)}");
        return 0;
    }
}
