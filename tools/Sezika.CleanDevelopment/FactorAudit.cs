using System.Text.Json;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;
using Sezika.Tooling;

namespace Sezika.RepositoryTrainer;

internal sealed record FactorPoint(LabelTotals Scores, int[] SelectedPositions);
internal sealed record FactorArm(int OrderSeed,int CandidateSeed,string OrderSha256,string ChoiceSha256,
    string ProfileSha256,string TrainingSha256,string EvaluationSha256,string CursorSha256,
    string WeightsSha256,string MomentsSha256,FactorPoint[] Points,SourceGradient[] Gradients,
    double GradientSeconds,double ProbeSeconds,double TrainSeconds,int Tokens,
    BooleanMetrics BoolQ,int MassiveCorrect);
internal sealed record FactorEvidence(string Status,string TrainerSha256,string ReferenceSha256,FactorArm[] Arms,
    bool DiagnosticOnly=true,bool QualityAccepted=false);

[JsonSerializable(typeof(FactorEvidence))]
internal partial class FactorJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    internal static int FactorAudit(string[] args)
    {
        if (args.Length!=8 || args[3] is not ("tiny" or "full") ||
            !int.TryParse(args[6],out int seconds) || seconds is <1 or >900)
            throw new ArgumentException("factor-audit inputs experiment tiny|full trainer-sha new-output seconds cancel");
        using var budget=new RunBudget(seconds,args[7]);
        string Old(string name)=>Data.Within(args[1],name);
        string New(string name)=>Data.Within(args[2],name);
        string Hash(string path)=>Data.FileHash(path,budget);
        var priorSha=Hash(Old("verified.json"));
        if (priorSha!="6aa8f103039313361fd9e998c1b0815676175e9ab69021c078075128f37f7d96" ||
            Hash(New("build-out/Sezika.CleanDevelopment.exe"))!=args[4] || Path.Exists(args[5]))
            throw new InvalidDataException("Factor audit requires the frozen study, trainer and new output.");
        var previous=Assets.Read(Old("verified.json"),LabelEvidenceJson.Default.LabelStudyEvidence)
            .Runs.Single(a=>a.Arm=="six29");
        var rows=BiasRows.Load(Old("rows.jsonl"),BiasPackage,budget);
        var previousDev=ExtraSnli(Old("previous.jsonl"),rows,budget);
        TrainingRow[][] groups=[rows.Where(x=>x.Split=="development" && x.Source!.Dataset==SnliSource).ToArray(),
            previousDev,ExtraSnli(Old("next.jsonl"),rows,budget,previousDev)];
        var boolQ=rows.Where(x=>x.Split=="development" && x.Source!.Dataset==BiasRows.BoolQ).ToArray();
        var arms=new List<FactorArm>();
        var processes=new HashSet<(int,DateTime)>();
        CudaDeviceInfo? device=null;
        VerifyFactors(rows,budget);
        foreach(var (order,candidate) in new[]{(29,29),(29,17),(17,29),(17,17)})
        {
            budget.Check();
            var stem=$"o{order}c{candidate}";
            string root=stem+"-train-data/";
            string cursorSha=Hash(New(root+"cursor.json")),profileSha=Hash(New(stem+"-profile-data/result.json"));
            var cursor=Assets.Read(New(root+"cursor.json"),ExperimentJson.Default.BiasCheckpoint);
            var cp=Assets.Read(New(root+"checkpoint.json"),TrainerJson.Default.CheckpointReceipt);
            var schedule=FactorStream(rows,order,candidate,budget);
            var progress=ProgressAt(schedule,8,16,budget);
            var run=$"bias-v5-factors-fixed29-o{order}-c{candidate}-six-b8-v1";
            var sequence=Data.Hash(string.Join("\n",schedule.Select(x=>x.Row.RecordId)));
            string choice=Data.Hash(string.Join("\n",schedule.Take(FactorPrefixRows).Select(x=>x.Row)
                .Where(x=>x.Type==MarkerQuestionType.Choice).OrderBy(x=>x.RecordId,StringComparer.Ordinal)
                .Select(x=>Data.Hash(JsonSerializer.SerializeToUtf8Bytes(x,TrainerJson.Default.TrainingRow)))));
            if (cursor.ProfileSha256!=profileSha || cursor.Progress!=progress || cursor.CheckpointSha256!=Hash(New(root+"checkpoint.json")) ||
                cp is not {SchemaVersion:1,CompletedUpdates:16} || cp.RunId!=run || cp.CorpusScheduleSha256!=ProgressDigest(progress) ||
                cp.WeightsSha256!=Hash(New(root+"weights.safetensors")) || cp.MomentsSha256!=Hash(New(root+"moments.safetensors")))
                throw new InvalidDataException("Factor checkpoint mismatch.");
            BiasResult Read(string mode)
            {
                string name=stem+"-"+mode;
                string result=New(name+"-data/result.json");
                var launch=Assets.Read(New(name+".result.json"),ExecutionJsonContext.Default.ExecutionResult);
                var a=launch.ArgumentList;
                var r=Assets.Read(result,ExperimentJson.Default.BiasResult,4*1024*1024);
                bool profile=mode=="profile",eval=mode=="evaluate";
                device??=r.Device;
                var plan=Data.Hash(run+"\n"+args[4]+"\n"+device.Uuid+"\nactive-mean-unicode-1e-5-1e-3-wd0.01");
                var inputs=new InputIdentity(plan,BiasPackage,BiasPackage,IndependentModelLoader.ConvertedEncoderSha256,
                    IndependentModelLoader.TokenizerSha256,sequence,CudaFullEncoderTrainer.BackwardManifestSha256);
                if (launch is not { Status:"PASS",CleanupStatus:"PASS",RemainingProcesses:0,Processes.Length:1,
                        ExecutionStatus:"SUCCEEDED",ExitCode:0,InputComplete:true,OutputComplete:true,Errors.Length:0 } ||
                    Path.GetFullPath(launch.Executable)!=New("build-out/Sezika.CleanDevelopment.exe") ||
                    Path.GetFullPath(launch.OutputDirectory)!=New(name) || a.Length!=20 || a[0]!="v5-factors" ||
                    a[1]!=mode || a[2]!="sqrt" || a[3]!="8" || Path.GetFullPath(a[4])!=Old("rows.jsonl") ||
                    Path.GetFullPath(a[5])!=Old("base/base") || a[6]!=device.Uuid || Path.GetFullPath(a[7])!=New(name+"-data") ||
                    a[8]!=(mode=="train"?"16":"0") || (profile?a[9]!="-":Path.GetFullPath(a[9])!=New(stem+"-profile-data/result.json")) ||
                    a[10]!=(profile?"-":profileSha) || (eval?Path.GetFullPath(a[11])!=New(stem+"-train-data"):a[11]!="-") ||
                    a[12]!=(eval?cursorSha:"-") || a[15]!=order.ToString() || a[16]!="six" || a[19]!=candidate.ToString() ||
                    Path.GetFullPath(a[17])!=Old("previous.jsonl") || Path.GetFullPath(a[18])!=Old("next.jsonl") ||
                    launch.RootPid!=r.Pid || launch.Processes[0].Pid!=r.Pid || !processes.Add((r.Pid,r.StartedUtc)) ||
                    launch.Processes[0].Started?.UtcDateTime!=r.StartedUtc || r.PeakBytes is 0 or >LaptopBudget ||
                    r is not {Arm:"sqrt",BatchSize:8,ExperimentalOnly:true,QualityAccepted:false,Calibrated:false,
                        Labels:{Recipe:"six",PreviousSha256:NewSnliSha,NextSha256:NextSnliSha,Factors:not null}} ||
                    r.Labels.Seed!=order || r.Labels.Factors.CandidateSeed!=candidate || r.Device!=device ||
                    r.Mode!=mode || r.Inputs!=inputs || cp.Inputs!=inputs || r.BinarySha256!=args[4] ||
                    r.InitialUpdates!=(eval?16:0) || r.Progress!=(profile?ProgressAt(schedule,8,2,budget):progress) ||
                    r.CursorSha256!=(profile?null:cursorSha))
                    throw new InvalidDataException($"Input or process mismatch {name}.");
                var log=New(name+"/stdout.bin");
                if (launch.StandardOutputBytes is <1 or >262144 || new FileInfo(log).Length!=launch.StandardOutputBytes ||
                    File.ReadAllLines(log).LastOrDefault()?.EndsWith("sha="+Hash(result),StringComparison.Ordinal)!=true)
                    throw new InvalidDataException($"Result digest mismatch {name}.");
                return r;
            }
            var profile=Read("profile");
            var train=Read("train");
            var eval=Read("evaluate");
            var trace=train.Labels!;
            var details=trace.Factors!;
            if (profile.MaximumTested!=profile.MaximumTokens || train.MaximumTokens!=profile.MaximumTokens ||
                eval.MaximumTokens!=profile.MaximumTokens || profile.StartedUtc>=train.StartedUtc || train.StartedUtc>=eval.StartedUtc ||
                trace.PreUpdate.Rows!=progress.Snli || train.Tokens<=0 || eval.Tokens!=0 || eval.Labels!.PreUpdate.Rows!=0 ||
                !trace.Points.Select(p=>p.Updates).SequenceEqual(Enumerable.Range(1,16)) || eval.Labels.Points.Length!=1 ||
                eval.BoolQ is not {Predictions.Length:BoolQRows} || boolQ.Length!=BoolQRows)
                throw new InvalidDataException("Incomplete factor trace.");
            int expected=0;
            for(int i=0;i<16;i++)
            {
                budget.Check();
                var batch=schedule.AsSpan(i*8,8).ToArray();
                int s=batch.Count(x=>x.Row.Source!.Dataset==SnliSource),m=batch.Count(x=>x.Row.Source!.Dataset=="AmazonScience/massive");
                if (s==0 || m==0) continue;
                var g=details.Gradients[expected++];
                if (g.Step!=i+1 || g.SnliRows!=6*s || g.MassiveRows!=m || g.SnliTokens<=0 || g.MassiveTokens<=0)
                    throw new InvalidDataException("Missing gradient observation.");
                foreach(var t in new[]{g.Choice,g.FinalNorm})
                {
                    double product=t.MassiveL2*t.SnliL2;
                    if (t.MassiveL2<0 || t.SnliL2<0 || (product==0?t.Cosine!=null || t.Dot!=0:
                        t.Cosine==null || Math.Abs(t.Dot/product-t.Cosine.Value)>1e-10))
                        throw new InvalidDataException("Gradient statistics differ.");
                }
            }
            if (details.Gradients.Length!=expected) throw new InvalidDataException("Extra source observations.");
            var points=trace.Points.Select(point=>
            {
                budget.Check();
                var positions=new int[4];
                foreach(var group in new[]{point.Fixed,point.Additional,point.Next})
                    for(int j=0;j<4;j++) positions[j]+=group.Errors.Positions.AllPositions[j];
                if (positions.Sum()!=1152) throw new InvalidDataException("Missing position counts.");
                return new FactorPoint(Aggregate(point,groups,budget),positions);
            }).ToArray();
            if(points[^1].Scores.PointSha256!=Aggregate(eval.Labels.Points[0],groups,budget).PointSha256 ||
                (order==29 && candidate==29 && previous.Development.Take(2).Any(x=>x.PointSha256!=points[x.Updates-1].Scores.PointSha256)))
                throw new InvalidDataException("Endpoint replay or historical anchor differs.");
            for(int i=0;i<boolQ.Length;i++)
            {
                budget.Check();
                var prediction=eval.BoolQ.Predictions[i];
                if(ObserveBoolean(boolQ[i],_=>new(prediction.CrossEntropy,[prediction.PFalse,prediction.PTrue]),budget)!=prediction)
                    throw new InvalidDataException("Boolean record mismatch.");
            }
            var massive=eval.Choices.Single(x=>x.Source=="AmazonScience/massive");
            if (massive.Rows!=64 || MeasureBoolean(eval.BoolQ.Predictions,budget)!=eval.BoolQ.Metrics)
                throw new InvalidDataException("Cross-task denominator differs.");
            arms.Add(new(order,candidate,sequence,choice,profileSha,Hash(New(root+"result.json")),
                Hash(New(stem+"-evaluate-data/result.json")),cursorSha,cp.WeightsSha256,cp.MomentsSha256,points,
                details.Gradients,details.GradientSeconds,trace.ProbeSeconds,train.ComputeSeconds,train.Tokens,
                eval.BoolQ.Metrics,massive.TopMatches));
            Console.WriteLine($"Verified {stem}, steps={points.Length}, source comparisons={expected}.");
            if (args[3]=="tiny") break;
        }
        string output=Path.GetFullPath(args[5]);
        var report=new FactorEvidence(arms.Count==4?"PASS_FIXED_PREFIX_2X2":"PASS_ANCHOR_ONLY",args[4],priorSha,arms.ToArray());
        Data.WriteNew(Data.Within(Path.GetDirectoryName(output)!,Path.GetFileName(output)),report,FactorJson.Default.FactorEvidence);
        Console.WriteLine($"{report.Status} SHA={Data.FileHash(output,budget)}");
        return 0;
    }
}
