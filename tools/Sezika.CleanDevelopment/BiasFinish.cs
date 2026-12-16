using System.Text.Json.Serialization;
using Sezika.Cuda;
using Sezika.Tooling;

namespace Sezika.RepositoryTrainer;

internal sealed record VerifiedStage(int From, BiasProgress Progress, string CursorSha256,
    string WeightsSha256, string MomentsSha256, string TrainSha256, string EvaluationSha256,
    string ComparisonSha256, int TrainPid, int EvaluationPid, int Tokens, double TrainSeconds,
    double SaveSeconds, double EvaluationSeconds, double TokensPerSecond, BooleanMetrics BoolQ,
    int ContrastCorrect, int ChoiceCorrect, int ChangedCandidate);
internal sealed record EpochEvidence(string Status, InputIdentity Inputs, string TrainerSha256,
    string ProfileSha256, string StartingEvaluationSha256, VerifiedStage[] Stages,
    bool ExperimentalOnly = true, bool QualityAccepted = false, bool Calibrated = false);

[JsonSerializable(typeof(VerifiedStage))]
[JsonSerializable(typeof(EpochEvidence))]
internal partial class FinishJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // These pins apply only to the frozen six-source private v5 run. A rebuild is a different run.
    private const string FrozenExe = "927ae2ebdbc38b97c14aae641aa4788eb3ca413ea300dd7afe62eabc4531331a";
    private const string FrozenProfile = "2b2569cad7891b09d3eba80869f1f4b48ff188db6d76d989d5b60caee00bc744";
    private const string Frozen128 = "8a39fba9ad237161937eee810741de9e6962562a37873960357ba06a4dde139b";
    private const int FinalStep = (BiasRows.Train + 7) / 8;

    private static int[] RemainingStages(int start) => start switch
    {
        128 => [768, 1536, FinalStep],
        768 => [1536, FinalStep],
        1536 => [FinalStep],
        _ => throw new InvalidDataException("Expected a verified boundary.")
    };

    private static void CheckEndpoint(BiasProgress p)
    {
        if (p is not { Updates: FinalStep, Records: BiasRows.Train, BoolQYes: 5330, BoolQNo: 3184,
            Civil: 2048, Emotions: 2048, Massive: 2048, Snli: 2048, HelpSteer: 1024,
            Heads: { Choice: 2216, Boolean: 2217, Score: 1024 } } || p.Records - (p.Updates - 1) * 8 != 2)
            throw new InvalidDataException("The complete v5 EOF and two-row final batch are required.");
    }

    private static void CheckActions(BiasResult training, BiasResult evaluation)
    {
        if (training is not { Mode: "train", MeanLoss: not null, Tokens: > 0, ComputeSeconds: > 0,
                SaveSeconds: > 0, CursorSha256.Length: 64, BoolQ: null } ||
            evaluation is not { Mode: "evaluate", BoolQ.Predictions.Length: 913,
                BoolQ.Pairs.Length: 6, Choices.Length: 2, Tokens: 0, MeanLoss: null, ComputeSeconds: > 0 } ||
            training.Pid == evaluation.Pid && training.StartedUtc == evaluation.StartedUtc ||
            training.StartedUtc >= evaluation.StartedUtc || training.CursorSha256 != evaluation.CursorSha256 ||
            training.Progress != evaluation.Progress || training.InitialUpdates >= training.Progress.Updates ||
            evaluation.InitialUpdates != training.Progress.Updates ||
            !evaluation.Choices.Select(c => c.Source).Order(StringComparer.Ordinal)
                .SequenceEqual(["AmazonScience/massive", "stanfordnlp/snli"]) ||
            evaluation.Choices.Any(c => c is not { Rows:64, Rotations:64, Type:"Choice" } ||
                c.TopMatches is <0 or >64 || c.ChangedCandidate is <0 or >64))
            throw new InvalidDataException("Independent readback, clocks or development denominators differ.");
    }

    internal static void FinishChecks(RunBudget budget)
    {
        budget.Check();
        static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Invalid epoch accepted.");
        }
        var p = new BiasProgress(FinalStep, BiasRows.Train, new(2216,2217,1024),5330,3184,2048,2048,2048,2048,1024);
        if (!RemainingStages(1536).SequenceEqual([2217]) || !RemainingStages(128).SequenceEqual([768,1536,2217]))
            throw new InvalidDataException("Missing training stages.");
        CheckEndpoint(p);
        Reject(() => RemainingStages(0));
        Reject(() => RemainingStages(2217));
        Reject(() => CheckEndpoint(p with { Records = 17728 }));
        Reject(() => CheckEndpoint(p with { Civil = 2047, Emotions = 2049 }));
        Reject(() => CheckEndpoint(p with { Heads = new(2217,2217,1024) }));
        Console.WriteLine("PASS v5 continuation, six source EOF, short batch, update clocks and invalid starts.");
    }

    // Start with the frozen step 128 evaluation or a previously verified intermediate evaluation.
    // An externally started first stage is accepted only with its actual, matching execution receipt.
    internal static int FinishBias(string[] args)
    {
        if (args.Length != 9 || !int.TryParse(args[3], out int start) || !int.TryParse(args[8], out int seconds) ||
            seconds is <1 or >28800 || !OperatingSystem.IsWindows())
            throw new ArgumentException("v5-finish frozen-root checkpoint-parent start previous-eval eval-sha first-training-execution|- new-log-root seconds");
        var targets = RemainingStages(start);
        var frozen = Path.GetFullPath(args[1]);
        var folder = Path.GetFullPath(args[2]);
        var logs = Path.GetFullPath(args[7]);
        var cancel = Data.Within(folder, "CANCEL");
        var stop = Data.Within(folder, "STOP");
        using var budget = new RunBudget(seconds,cancel);
        budget.Check();
        if (Path.Exists(stop) || Path.Exists(logs) || !Directory.Exists(folder))
            throw new IOException("Stopped, missing checkpoint parent or non-fresh log destination.");
        var exe = Data.Within(frozen,"pilot4-out/Sezika.CleanDevelopment.exe");
        var profile = Data.Within(frozen,"p4-data/result.json");
        var rows = Data.Within(frozen,"rows.jsonl");
        string previous = Path.GetFullPath(args[4]), previousSha = args[5];
        if (Data.FileHash(exe,budget)!=FrozenExe || Data.FileHash(profile,budget)!=FrozenProfile ||
            Data.FileHash(rows,budget)!=BiasPackage || Data.FileHash(previous,budget)!=previousSha ||
            start==128 && previousSha!=Frozen128)
            throw new InvalidDataException("Frozen input or starting evaluation mismatch.");
        var proof = Assets.Read(profile, ExperimentJson.Default.BiasResult);
        var stream = BiasSchedule.Build(BiasRows.Load(rows, BiasPackage, budget), "sqrt", budget);
        CheckEndpoint(ProgressAt(stream,8,FinalStep,budget));
        if (proof.Inputs.OrderSha256 != Data.Hash(string.Join("\n",stream.Select(s=>s.Row.RecordId))))
            throw new InvalidDataException("Training order differs.");
        Directory.CreateDirectory(logs);
        var stages = new List<VerifiedStage>();
        string Checkpoint(int step) => Data.Within(step==128 ? frozen : folder,$"s{step}-data");
        BiasResult Read(string file, int step)
        {
            var r = Assets.Read(file, ExperimentJson.Default.BiasResult);
            if (r is not { Arm:"sqrt", BatchSize:8, ExperimentalOnly:true, QualityAccepted:false,
                    Calibrated:false, CursorSha256.Length:64 } || r.BinarySha256!=FrozenExe ||
                r.Device!=proof.Device || r.Inputs!=proof.Inputs || r.MaximumTokens!=proof.MaximumTokens ||
                r.PeakBytes is 0 or >LaptopBudget || r.Progress!=ProgressAt(stream,8,step,budget))
                throw new InvalidDataException("Frozen report mismatch.");
            return r;
        }
        var prior = Read(previous,start);
        if (prior.Mode!="evaluate" || prior.InitialUpdates!=start ||
            Data.FileHash(Data.Within(Checkpoint(start),"cursor.json"),budget)!=prior.CursorSha256)
            throw new InvalidDataException("Missing prior evaluation or cursor.");

        ExecutionResult Execute(string label, string[] argv, int limit)
        {
            budget.Check();
            if (Path.Exists(stop) || budget.RemainingSeconds<limit+80)
                throw new OperationCanceledException("STOP or insufficient stage budget.");
            if (Data.FileHash(exe,budget)!=FrozenExe) throw new InvalidDataException("Trainer changed.");
            var request = new ExecutionRequest
            {
                Executable=exe, ArgumentList=argv, WorkingDirectory=frozen, OutputDirectory=Data.Within(logs,label),
                TimeoutSeconds=limit+35, CleanupSeconds=10, MaximumProcesses=2, MaximumInputBytes=0,
                MaximumOutputBytes=4_000_000, CancelFile=cancel, Environment = { ["DOTNET_PROCESSOR_COUNT"]="4" }
            };
            Data.WriteNew(Data.Within(logs,label+".req.json"),request,ExecutionJsonContext.Default.ExecutionRequest);
            var bounds = new Budget(limit+65,cancel,budget.Token);
            var receipt=ProcessExecutor.ExecuteAsync(request,bounds,budget.Token).GetAwaiter().GetResult();
            Data.WriteNew(Data.Within(logs,label+".result.json"),receipt,ExecutionJsonContext.Default.ExecutionResult);
            return receipt;
        }
        void Confirm(ExecutionResult result, string[] argv, BiasResult r)
        {
            if (result is not { Status:"PASS", ExecutionStatus:"SUCCEEDED", CleanupStatus:"PASS", ExitCode:0,
                    RemainingProcesses:0, Processes.Length:1, InputComplete:true, OutputComplete:true } ||
                result.RootPid!=r.Pid || result.Processes[0].Pid!=r.Pid ||
                result.Processes[0].Started?.UtcDateTime!=r.StartedUtc ||
                Path.GetFullPath(result.Executable)!=exe || result.ArgumentList.Length!=argv.Length)
                throw new InvalidDataException("Missing execution identity or cleanup evidence.");
            for(int i=0;i<argv.Length;i++)
            {
                budget.Check();
                bool path = i is 4 or 5 or 7 or 9 or 11 or 14;
                string actual = result.ArgumentList[i];
                if (path ? Path.GetFullPath(actual)!=Path.GetFullPath(argv[i]) : actual!=argv[i])
                    throw new InvalidDataException($"Execution argument differs at {i}.");
            }
        }
        int from=start;
        foreach(int target in targets)
        {
            budget.Check();
            Console.WriteLine($"v5 boundary {from} -> {target}");
            var dest=Checkpoint(target);
            var evaluationRoot=Data.Within(logs,$"val{target}-data");
            string[] Arguments(bool train, string cursor) =>
                ["v5",train?"train":"evaluate","sqrt","8",rows,Data.Within(frozen,"base"),proof.Device.Uuid,
                train?dest:evaluationRoot,train?target.ToString():"0",profile,FrozenProfile,train?Checkpoint(from):dest,
                cursor,train?"5200":"1200",cancel];
            var trainArgs=Arguments(true,prior.CursorSha256!);
            var execution=from==start && args[6]!="-"
                ? Assets.Read(args[6],ExecutionJsonContext.Default.ExecutionResult)
                : Execute($"s{target}",trainArgs,5200);
            var trainFile=Data.Within(dest,"result.json");
            var trained=Read(trainFile,target);
            Confirm(execution,trainArgs,trained);
            var cursorPath=Data.Within(dest,"cursor.json");
            var cursor=Assets.Read(cursorPath,ExperimentJson.Default.BiasCheckpoint);
            var cpPath=Data.Within(dest,"checkpoint.json");
            if (trained.InitialUpdates!=from || cursor.Progress!=trained.Progress || cursor.ProfileSha256!=FrozenProfile ||
                Data.FileHash(cursorPath,budget)!=trained.CursorSha256 || Data.FileHash(cpPath,budget)!=cursor.CheckpointSha256)
                throw new InvalidDataException("Training cursor or checkpoint mismatch.");
            var cp=Assets.Read(cpPath,TrainerJson.Default.CheckpointReceipt);
            // The independent frozen evaluator verifies both full safetensors, loads them, then predicts.
            var evalArgs=Arguments(false,trained.CursorSha256!);
            var validation=Execute($"val{target}",evalArgs,1200);
            var evalFile=Data.Within(evaluationRoot,"result.json");
            var evaluated=Read(evalFile,target);
            Confirm(validation,evalArgs,evaluated);
            CheckActions(trained,evaluated);
            var evalSha=Data.FileHash(evalFile,budget);
            var comparison=Data.Within(logs,$"compare{target}.json");
            CompareBias(["compare",rows,previous,previousSha,evalFile,evalSha,comparison,"120",cancel]);
            budget.Check();
            var diag=evaluated.BoolQ!;
            var record=new VerifiedStage(from,trained.Progress,trained.CursorSha256!,cp.WeightsSha256,
                cp.MomentsSha256,Data.FileHash(trainFile,budget),evalSha,Data.FileHash(comparison,budget),
                trained.Pid,evaluated.Pid,trained.Tokens,trained.ComputeSeconds,trained.SaveSeconds,
                evaluated.ComputeSeconds,trained.Tokens/trained.ComputeSeconds,diag.Metrics,diag.PairsCorrect,
                evaluated.Choices.Sum(c=>c.TopMatches),evaluated.Choices.Sum(c=>c.ChangedCandidate));
            Data.WriteNew(Data.Within(logs,$"verified{target}.json"),record,FinishJson.Default.VerifiedStage);
            Console.WriteLine($"Verified step={target}, tokens/s={record.TokensPerSecond:F1}, AUC={diag.Metrics.RocAuc:F4}");
            stages.Add(record);
            prior=evaluated;
            previous=evalFile;
            previousSha=evalSha;
            from=target;
        }
        budget.Check();
        CheckEndpoint(prior.Progress);
        Data.WriteNew(Data.Within(logs,"epoch.json"),new EpochEvidence("PASS_PRIVATE_SIX_SOURCE_EPOCH",
            proof.Inputs,FrozenExe,FrozenProfile,args[5],stages.ToArray()),FinishJson.Default.EpochEvidence);
        return 0;
    }
}
