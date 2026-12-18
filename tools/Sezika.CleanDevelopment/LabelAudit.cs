using System.Text.Json;
using System.Text.Json.Serialization;
using Sezika.Cuda;
using Sezika.Tooling;

namespace Sezika.RepositoryTrainer;

internal sealed record LabelTotals(int Updates, LabelMatrix Matrix, int Hits, int AllCorrect, int SameWrong,
    int SamePosition, double FamilyMacro, string PointSha256);
internal sealed record LabelRunEvidence(string Arm, string OrderSha256, string ProfileSha256, string TrainSha256,
    string EvaluationSha256, string CursorSha256, string WeightsSha256, string MomentsSha256, int TrainPid, int EvaluationPid,
    LabelMatrix Train, LabelTotals[] Development, BooleanMetrics BoolQ, int Pairs, int Massive);
internal sealed record LabelStudyEvidence(string Status, string TrainerSha256, string InventorySha256,
    LabelRunEvidence[] Runs, PairedOutcomes[] Pairings, bool ExperimentalOnly=true, bool QualityAccepted=false);

[JsonSerializable(typeof(LabelStudyEvidence))]
internal partial class LabelEvidenceJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    private static LabelTotals Aggregate(LabelPoint point, TrainingRow[][] cohorts, RunBudget budget)
    {
        int[][] votes=[new int[4],new int[4],new int[4]];
        int[][] consensus=[new int[4],new int[4],new int[4]];
        int[] truth=new int[3];
        int hits=0, correct=0, wrong=0, position=0, families=0;
        double macro=0;
        LabelCohort[] results=[point.Fixed,point.Additional,point.Next];
        for (int c=0;c<3;c++)
        {
            budget.Check();
            var errors=results[c].Errors;
            var matrix=results[c].Matrix;
            var sample=cohorts[c];
            if (errors.Items.Length!=64 || matrix.Rows!=64 || errors.Positions.SampleSha256!=
                Data.Hash(string.Join("\n",sample.Select(x=>x.RecordId)))) throw new InvalidDataException("Sample mismatch.");
            for (int i=0;i<64;i++)
            {
                budget.Check();
                var row=sample[i];
                var item=errors.Items[i];
                if (item.RecordSha256!=Data.Hash(row.RecordId) || item.FamilySha256!=row.Family ||
                    item.CorrectLabel!=row.Candidates[UniqueMaximum(row.Target,3)].Text)
                    throw new InvalidDataException("Invalid question identity.");
            }
            var distribution=Distribution(sample,"development",budget);
            for (int i=0;i<3;i++)
            {
                int count=distribution.TargetPosition[i].Sum();
                if (matrix.Truth[i]!=count || matrix.Votes[i].Sum()!=count*6 || matrix.Consensus[i].Sum()!=count ||
                    matrix.Votes[i].Any(x=>x<0) || matrix.Consensus[i].Any(x=>x<0))
                    throw new InvalidDataException("Wrong label denominator.");
                truth[i]+=count;
                for (int j=0;j<4;j++)
                {
                    votes[i][j]+=matrix.Votes[i][j];
                    consensus[i][j]+=matrix.Consensus[i][j];
                }
            }
            var summary=errors.Overall;
            _=PairSemantics("self","self","identity",errors,errors,budget);
            hits+=summary.Hits;
            correct+=summary.StableCorrect;
            wrong+=summary.StableWrong;
            position+=errors.Positions.OnePosition;
            families+=summary.Families;
            macro+=summary.Families*summary.FamilyMacroAccuracy;
        }
        if (families!=138 || hits!=votes[0][0]+votes[1][1]+votes[2][2])
            throw new InvalidDataException("Cohort count or semantic hits changed.");
        return new(point.Updates,new(192,votes,consensus,truth),hits,correct,wrong,position,macro/families,
            Data.Hash(JsonSerializer.Serialize(point,LabelJson.Default.LabelPoint)));
    }

    // Audit a fresh 0..64 short study. Do not admit other checkpoints or retroactively
    // treat a different sampling recipe as an independent rerun of a previous branch.
    internal static int LabelAudit(string[] args)
    {
        if (args.Length!=7 || args[2] is not ("tiny" or "baseline" or "full") ||
            !int.TryParse(args[5],out int seconds) || seconds is <1 or >1500)
            throw new ArgumentException("label-audit root tiny|baseline|full trainer-sha new-output seconds cancel");
        using var budget=new RunBudget(seconds,args[6]);
        string At(string name)=>Data.Within(args[1],name);
        string Pin(string name)=>Data.FileHash(At(name),budget);
        bool Same(string file,string relative)=>Path.GetFullPath(file)==At(relative);
        if (Path.Exists(args[4]) || Pin("build-out/Sezika.CleanDevelopment.exe")!=args[3] ||
            Pin("base/base/encoder.safetensors")!=IndependentModelLoader.ConvertedEncoderSha256 ||
            Pin("base/base/tokenizer/tokenizer.json")!=IndependentModelLoader.TokenizerSha256)
            throw new InvalidDataException("Study binary, base model or destination differs.");
        var inputs=Assets.Read(At("inventory.json"),LabelJson.Default.LabelInputs);
        if (inputs is not { PackageSha256:BiasPackage,PreviousSha256:NewSnliSha,NextSha256:NextSnliSha,Schedules.Length:4 })
            throw new InvalidDataException("Wrong label inventory.");
        var rows=BiasRows.Load(At("rows.jsonl"),BiasPackage,budget);
        var extra=ExtraSnli(At("previous.jsonl"),rows,budget);
        TrainingRow[][] sample=[rows.Where(x=>x.Split=="development" && x.Source!.Dataset==SnliSource).ToArray(),
            extra,ExtraSnli(At("next.jsonl"),rows,budget,extra)];
        var dev=rows.Where(x=>x.Split=="development" && x.Source!.Dataset==BiasRows.BoolQ).ToArray();
        var seen=new HashSet<(int,DateTime)>();
        var results=new List<LabelRunEvidence>(8);
        var pairs=new List<PairedOutcomes>(18);
        CudaDeviceInfo? device=null;
        foreach (int seed in args[2]=="tiny"?new[]{17}:new[]{17,29})
        {
            LabelPoint? last=null;
            string[] recipes=args[2]=="full"?["single","six","balanced","focal"]:["single"];
            foreach (string recipe in recipes)
            {
                budget.Check();
                string stem=recipe+seed;
                Console.WriteLine($"Checking {stem} checkpoints, replay and metrics");
                bool balanced=recipe is "balanced" or "focal";
                var stream=BiasSchedule.Build(rows,"sqrt",budget,seed,balanced);
                var progress=ProgressAt(stream,8,64,budget);
                string order=Data.Hash(string.Join("\n",stream.Select(x=>x.Row.RecordId)));
                var schedule=inputs.Schedules.Single(x=>x.Seed==seed && x.Balanced==balanced);
                if (order!=schedule.OrderSha256 || progress.Records!=512 || progress.Snli!=58)
                    throw new InvalidDataException("Order or progress differs.");
                string root=stem+"-64-data/";
                string cursorSha=Pin(root+"cursor.json"), profileSha=Pin(stem+"-profile-data/result.json");
                var cursor=Assets.Read(At(root+"cursor.json"),ExperimentJson.Default.BiasCheckpoint);
                var cp=Assets.Read(At(root+"checkpoint.json"),TrainerJson.Default.CheckpointReceipt);
                string run=$"bias-v5-labels-{seed}-{recipe}-b8-v1";
                if (cursor.ProfileSha256!=profileSha || cursor.Progress!=progress || Pin(root+"checkpoint.json")!=cursor.CheckpointSha256 ||
                    cp is not {SchemaVersion:1,CompletedUpdates:64} || cp.RunId!=run || cp.Inputs.OrderSha256!=order ||
                    cp.CorpusScheduleSha256!=ProgressDigest(progress) || Pin(root+"weights.safetensors")!=cp.WeightsSha256 ||
                    Pin(root+"moments.safetensors")!=cp.MomentsSha256)
                    throw new InvalidDataException("Damaged label checkpoint.");

                BiasResult Read(string suffix,string mode)
                {
                    string name=stem+suffix;
                    var e=Assets.Read(At(name+".result.json"),ExecutionJsonContext.Default.ExecutionResult);
                    var a=e.ArgumentList;
                    var r=Assets.Read(At(name+"-data/result.json"),ExperimentJson.Default.BiasResult);
                    device??=r.Device;
                    bool profile=mode=="profile", eval=mode=="evaluate";
                    string expectedPlan=Data.Hash(run+"\n"+args[3]+"\n"+r.Device.Uuid+"\nactive-mean-unicode-1e-5-1e-3-wd0.01");
                    var expected=new InputIdentity(expectedPlan,BiasPackage,BiasPackage,IndependentModelLoader.ConvertedEncoderSha256,
                        IndependentModelLoader.TokenizerSha256,order,CudaFullEncoderTrainer.BackwardManifestSha256);
                    if (e is not { Status:"PASS",CleanupStatus:"PASS",ExecutionStatus:"SUCCEEDED",RemainingProcesses:0,
                            ExitCode:0,Processes.Length:1,InputComplete:true,OutputComplete:true,Errors.Length:0 } ||
                        !Same(e.Executable,"build-out/Sezika.CleanDevelopment.exe") || !Same(e.OutputDirectory,name) ||
                        a.Length!=19 || a[0]!="v5-labels" || a[1]!=mode || a[2]!="sqrt" || a[3]!="8" ||
                        !Same(a[4],"rows.jsonl") || !Same(a[5],"base/base") || a[6]!=device.Uuid ||
                        !Same(a[7],name+"-data") || a[8]!=(mode=="train"?"64":"0") ||
                        (profile?a[9]!="-":!Same(a[9],stem+"-profile-data/result.json")) || a[10]!=(profile?"-":profileSha) ||
                        (eval?!Same(a[11],stem+"-64-data"):a[11]!="-") || a[12]!=(eval?cursorSha:"-") ||
                        a[15]!=seed.ToString() || a[16]!=recipe || !Same(a[17],"previous.jsonl") || !Same(a[18],"next.jsonl") ||
                        r is not {Arm:"sqrt",BatchSize:8,ExperimentalOnly:true,QualityAccepted:false,Calibrated:false,
                            Labels:{PreviousSha256:NewSnliSha,NextSha256:NextSnliSha}} || r.Labels.Seed!=seed ||
                        r.Labels.Recipe!=recipe || r.Mode!=mode || r.BinarySha256!=args[3] || r.Device!=device ||
                        r.Inputs!=cp.Inputs || r.Inputs!=expected || r.PeakBytes is 0 or >LaptopBudget ||
                        r.InitialUpdates!=(eval?64:0) || r.Progress!=(profile?ProgressAt(stream,8,2,budget):progress) ||
                        r.CursorSha256!=(profile?null:cursorSha) || r.Pid!=e.RootPid || e.Processes[0].Pid!=r.Pid ||
                        e.Processes[0].Started?.UtcDateTime!=r.StartedUtc || !seen.Add((r.Pid,r.StartedUtc)))
                        throw new InvalidDataException($"Launch or input identity mismatch {name}.");
                    var log=At(name+"/stdout.bin");
                    if (e.StandardOutputBytes is <1 or >131072 || new FileInfo(log).Length!=e.StandardOutputBytes ||
                        File.ReadAllLines(log).LastOrDefault()?.EndsWith("sha="+Pin(name+"-data/result.json"),StringComparison.Ordinal)!=true)
                        throw new InvalidDataException($"Output digest mismatch {name}.");
                    return r;
                }

                var profile=Read("-profile","profile");
                var train=Read("-64","train");
                var eval=Read("-verify","evaluate");
                var trace=train.Labels!;
                if (profile.MaximumTested!=profile.MaximumTokens || train.MaximumTokens!=profile.MaximumTokens ||
                    eval.MaximumTokens!=profile.MaximumTokens || profile.StartedUtc>=train.StartedUtc || train.StartedUtc>=eval.StartedUtc ||
                    trace.PreUpdate.Rows!=58 || !trace.PreUpdate.Truth.SequenceEqual(
                        schedule.Prefixes.Single(x=>x.Updates==64).Training.TargetPosition.Select(t=>t.Sum())) ||
                    !trace.Points.Select(p=>p.Updates).SequenceEqual([1,16,64]) || train.Tokens<=0 ||
                    eval.Labels!.Points.Length!=1 || eval.Labels.PreUpdate.Rows!=0 || eval.Tokens!=0 ||
                    eval.BoolQ is not { Predictions.Length:BoolQRows,Pairs.Length:6 } || dev.Length!=BoolQRows)
                    throw new InvalidDataException("Incomplete or reordered trace.");
                var totals=trace.Points.Select(x=>Aggregate(x,sample,budget)).ToArray();
                var point=eval.Labels.Points.Single();
                if (totals[^1].PointSha256!=Aggregate(point,sample,budget).PointSha256 ||
                    point.Fixed.Errors.Positions.Original!=eval.Choices.Single(x=>x.Source==SnliSource))
                    throw new InvalidDataException("Independent SNLI evaluation did not reproduce the checkpoint.");
                for (int i=0;i<dev.Length;i++)
                {
                    budget.Check();
                    var p=eval.BoolQ.Predictions[i];
                    if (ObserveBoolean(dev[i],_=>new(p.CrossEntropy,[p.PFalse,p.PTrue]),budget)!=p)
                        throw new InvalidDataException("BoolQ sample differs.");
                }
                var massive=eval.Choices.Single(x=>x.Source=="AmazonScience/massive");
                if (MeasureBoolean(eval.BoolQ.Predictions,budget)!=eval.BoolQ.Metrics || massive.Rows!=64)
                    throw new InvalidDataException("Missing cross-task evidence.");
                if (last!=null)
                {
                    string from=results[^1].Arm;
                    pairs.Add(PairSemantics(from,stem,"fixed",last.Fixed.Errors,point.Fixed.Errors,budget));
                    pairs.Add(PairSemantics(from,stem,"additional",last.Additional.Errors,point.Additional.Errors,budget));
                    pairs.Add(PairSemantics(from,stem,"next",last.Next.Errors,point.Next.Errors,budget));
                }
                results.Add(new(stem,order,profileSha,Pin(root+"result.json"),Pin(stem+"-verify-data/result.json"),
                    cursorSha,cp.WeightsSha256,cp.MomentsSha256,train.Pid,eval.Pid,trace.PreUpdate,totals,
                    eval.BoolQ.Metrics,eval.BoolQ.PairsCorrect,massive.TopMatches));
                last=point;
                Console.WriteLine($"Verified {stem} SNLI={totals[^1].Hits}/1152.");
            }
        }
        var output=Path.GetFullPath(args[4]);
        var report=new LabelStudyEvidence("PASS_PRIVATE_64_"+args[2].ToUpperInvariant(),args[3],
            Pin("inventory.json"),results.ToArray(),pairs.ToArray());
        Data.WriteNew(Data.Within(Path.GetDirectoryName(output)!,Path.GetFileName(output)),report,
            LabelEvidenceJson.Default.LabelStudyEvidence);
        Console.WriteLine($"{report.Status} SHA={Data.FileHash(output,budget)}");
        return 0;
    }
}
