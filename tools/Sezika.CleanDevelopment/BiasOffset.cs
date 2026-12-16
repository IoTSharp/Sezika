using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record OffsetReport(string Status, int Step, string EvaluationSha256, string CursorSha256,
    string TrainingSampleSha256, int TrainingExamples, double PositiveMean, double NegativeMean,
    double Offset, BooleanMetrics Original, BooleanMetrics Centered, bool Calibrated, bool QualityAccepted);

[JsonSerializable(typeof(OffsetReport))]
internal partial class OffsetJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // A diagnostic counterfactual. Estimate a common intercept exclusively from the first
    // 32+32 training examples already seen by every checkpoint. No dev-fitted threshold.
    private static BooleanPrediction Center(BooleanPrediction original, double offset)
    {
        if (original.LogitMargin is not double margin || !double.IsFinite(margin) || !double.IsFinite(offset))
            throw new InvalidDataException("Cannot center a saturated or non-finite logit.");
        double corrected = margin - offset;
        float yes = (float)(1 / (1 + Math.Exp(-corrected)));
        float no = (float)(1 / (1 + Math.Exp(corrected)));
        return original with { PTrue=yes, PFalse=no, Prediction=yes==no ? null : yes>no,
            LogitMargin=corrected, CrossEntropy=Math.Log(1+Math.Exp(original.Truth ? -corrected : corrected)) };
    }

    internal static void OffsetChecks(RunBudget budget)
    {
        budget.Check();
        var p = new BooleanPrediction("a",true,true,.25f,.75f,Math.Log(3),-Math.Log(.75));
        var tie = Center(p,Math.Log(3));
        if (tie.Prediction!=null || tie.PTrue!=.5 || Math.Abs(tie.CrossEntropy-Math.Log(2))>1e-12 ||
            Center(p,0).PTrue!=.75f || Center(p,2).Prediction!=false || p.PTrue!=.75f)
            throw new InvalidDataException("Center transform mismatch.");
        try { Center(p with {LogitMargin=null},0); }
        catch(InvalidDataException) { Console.WriteLine("PASS offset identity, tie, shift, saturation."); return; }
        throw new InvalidDataException("Saturated logit accepted.");
    }

    internal static int MeasureOffset(string[] args)
    {
        if(args.Length!=9 || !int.TryParse(args[7],out int seconds) || seconds is <1 or >600)
            throw new ArgumentException("offset|snli-orders rows base checkpoint evaluation evaluation-sha output seconds cancel");
        using var budget=new RunBudget(seconds,args[8]);
        var destination=Path.GetFullPath(args[6]);
        _=Data.Within(Path.GetDirectoryName(destination)!,Path.GetFileName(destination));
        if(Path.Exists(destination) || Data.FileHash(args[4],budget)!=args[5]) throw new InvalidDataException("Fresh output and pinned evaluation required.");
        var evaluation=Assets.Read(args[4],ExperimentJson.Default.BiasResult);
        var rows=BiasRows.Load(args[1],BiasPackage,budget);
        var stream=BiasSchedule.Build(rows,"sqrt",budget);
        var initial=evaluation.InitialUpdates;
        var cursorPath=Data.Within(args[3],"cursor.json");
        if(evaluation is not {Mode:"evaluate",Arm:"sqrt",BatchSize:8,BoolQ.Predictions.Length:913,CursorSha256.Length:64} ||
            initial<16 || evaluation.Progress!=ProgressAt(stream,8,initial,budget) ||
            evaluation.Inputs.RecordsSha256!=BiasPackage || evaluation.Inputs.OrderSha256!=Data.Hash(string.Join("\n",stream.Select(x=>x.Row.RecordId))) ||
            Data.FileHash(cursorPath,budget)!=evaluation.CursorSha256) throw new InvalidDataException("Mismatched evaluation.");
        var cursor=Assets.Read(cursorPath,ExperimentJson.Default.BiasCheckpoint);
        var path=Data.Within(args[3],"checkpoint.json");
        var cp=Assets.Read(path,TrainerJson.Default.CheckpointReceipt);
        if(Data.FileHash(path,budget)!=cursor.CheckpointSha256 || cp.Inputs!=evaluation.Inputs ||
            cp.CompletedUpdates!=initial || cp.RunId!="bias-v5-17-sqrt-b8" || cursor.Progress!=evaluation.Progress ||
            cp.CorpusScheduleSha256!=ProgressDigest(cursor.Progress)) throw new InvalidDataException("Checkpoint mismatch.");
        var train=stream.Take(128).Select(x=>x.Row).Where(x=>x.Source!.Dataset==BiasRows.BoolQ).ToArray();
        if(train.Length!=64 || train.Any(r=>r.Split!="train") || train.Count(r=>r.Target[1]==1)!=32)
            throw new InvalidDataException("Balanced training reference missing.");
        var tokenizerPath=Data.Within(args[2],"tokenizer/tokenizer.json");
        if(Data.FileHash(tokenizerPath,budget)!=cp.Inputs.TokenizerSha256) throw new InvalidDataException("Tokenizer mismatch.");
        var tokenizer=new TokenizerJson(tokenizerPath,budget.Token);
        using var file=new TensorFile(Data.Within(args[3],"weights.safetensors"),cp.WeightsSha256,budget);
        var weights=Assets.LoadWeights(file,cp.Config,budget,out var head);
        double positive=0,negative=0;
        SnliOrders? orders=null;
        try
        {
            using var device=CudaDevice.Open(0);
            if(device.Info!=evaluation.Device) throw new InvalidDataException("Expected original GPU.");
            var baseline=device.GetMemorySnapshot();
            GpuAdmission.RequireMemory(baseline.FreeBytes,LaptopBudget);
            using(var model=new CudaFullEncoderTrainer(device,cp.Config,weights,head,LaptopBudget,budget.Token))
            {
                if(args[0]=="snli-orders")
                    orders=InspectOrders(rows,model,tokenizer,evaluation,args[5],budget);
                else for(int i=0;i<train.Length;i++)
                {
                    budget.Check();
                    var row=train[i];
                    var x=Workflow.Sequence(tokenizer,row,evaluation.MaximumTokens,false,budget,true);
                    var p=model.Evaluate(x.Sequence.TokenIds,x.Sequence.MarkerPositions,row.Type,x.Target,budget.Token).Probabilities;
                    double margin=Math.Log((double)p[1]/p[0]);
                    if(!double.IsFinite(margin)) throw new InvalidDataException("Saturated train logit.");
                    if(row.Target[1]==1) positive+=margin; else negative+=margin;
                    if(i==0 || (i+1)%16==0) Console.WriteLine($"Training reference {i+1}/64");
                }
            }
            Reclaimed(device,baseline);
        }
        finally { Assets.ClearWeights(weights); Array.Clear(head); }
        if(orders!=null)
        {
            Data.WriteNew(destination,orders,OrdersJson.Default.SnliOrders);
            Console.WriteLine($"SNLI step={initial}, same ID={orders.OneIdentity}, same position={orders.OnePosition}, mean correct={orders.MeanCorrect}");
            return 0;
        }
        double offset=(positive+negative)/64;
        var dev=rows.Where(r=>r.Split=="development" && r.Source!.Dataset==BiasRows.BoolQ).ToArray();
        var original=evaluation.BoolQ.Predictions;
        var centered=new BooleanPrediction[913];
        for(int i=0;i<centered.Length;i++)
        {
            budget.Check();
            var p=original[i];
            if(ObserveBoolean(dev[i],_=>new(p.CrossEntropy,[p.PFalse,p.PTrue]),budget)!=p)
                throw new InvalidDataException("Development identities or scores differ.");
            centered[i]=Center(p,offset);
        }
        if(MeasureBoolean(original,budget)!=evaluation.BoolQ.Metrics) throw new InvalidDataException("Original metrics differ.");
        var adjusted=MeasureBoolean(centered,budget);
        var report=new OffsetReport("diagnostic_train_intercept_only",initial,args[5],evaluation.CursorSha256,
            Data.Hash(string.Join("\n",train.Select(x=>x.RecordId))),64,positive/32,negative/32,
            offset,evaluation.BoolQ.Metrics,adjusted,false,false);
        Data.WriteNew(destination,report,OffsetJson.Default.OffsetReport);
        Console.WriteLine($"step={initial} offset={offset} centered true={adjusted.TruePredictionRate} BA={adjusted.BalancedAccuracy} AUC={adjusted.RocAuc}");
        return 0;
    }
}
