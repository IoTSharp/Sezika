using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record OrderDisagreement(int Rows,int Forwards,double MeanKl,double MeanCrossEntropy,
    double MeanMaxProbabilityRange,int StableCorrect,int StableWrong,int SamePosition);
internal sealed record ReplayReport(string Arm,string CursorSha256,string EvaluationSha256,
    OrderDisagreement Fixed,OrderDisagreement Additional,int Pid,bool DiagnosticOnly=true);
[JsonSerializable(typeof(ReplayReport))]
internal partial class ReplayJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // Read-only validation uses the original development split. No training targets
    // or gradient buffers participate in this separate score computation.
    internal static int ReplayConsistency(string[] args)
    {
        if(args.Length!=12 || args[1] is not ("control" or "treatment") ||
            !int.TryParse(args[10],out int seconds) || seconds is <1 or >900)
            throw new ArgumentException("consistency-replay control|treatment frozen-root dev checkpoint evaluation evaluation-sha paired paired-sha output seconds cancel");
        using var budget=new RunBudget(seconds,args[11]);
        var output=Path.GetFullPath(args[9]);
        if(Path.Exists(output) || Data.FileHash(args[5],budget)!=args[6] || Data.FileHash(args[7],budget)!=args[8])
            throw new InvalidDataException("Evaluation or destination mismatch.");
        var matched=Assets.Read(args[7],ConsistencyAuditJson.Default.ConsistencyComparison);
        bool control=args[1]=="control";
        if(matched.Status!="PASS_MATCHED_PRIVATE_CONSISTENCY" || matched.QualityAccepted ||
            matched.ReferenceEvaluationSha256!="b1310d4810f182a9630abfbadd1ecd467f0c49e3a3bc5988d24359db46e308a6" ||
            args[6]!=(control?matched.ReferenceEvaluationSha256:matched.EvaluationSha256))
            throw new InvalidDataException("Matched arm differs.");
        var evaluation=Assets.Read(args[5],PositionJson.Default.PositionRun);
        string cursorSha=control?"d89a3ebe6575df5ab79183bf4d781181ea5cb715e50a1082fc7b8d0d4a9fbf10":matched.CursorSha256;
        string At(string name)=>Data.Within(args[4],name);
        var cursor=Assets.Read(At("cursor.json"),ExperimentJson.Default.BiasCheckpoint);
        var cp=Assets.Read(At("checkpoint.json"),TrainerJson.Default.CheckpointReceipt);
        CheckEndpoint(cursor.Progress);
        if(evaluation is not { Mode:"evaluate",Evaluation:not null } ||
            Data.FileHash(At("cursor.json"),budget)!=cursorSha || evaluation.CursorSha256!=cursorSha ||
            Data.FileHash(At("checkpoint.json"),budget)!=cursor.CheckpointSha256 || cp.Inputs!=evaluation.Inputs ||
            cp.RunId!=(control?PositionRunId:ConsistencyRunId) || cp.CompletedUpdates!=FinalStep ||
            cp.CorpusScheduleSha256!=ProgressDigest(cursor.Progress) || cursor.Progress!=evaluation.Progress)
            throw new InvalidDataException("Checkpoint differs.");
        var rows=BiasRows.Load(Data.Within(args[2],"rows.jsonl"),BiasPackage,budget);
        var extra=ExtraSnli(args[3],rows,budget);
        string path=Data.Within(args[2],"base/tokenizer/tokenizer.json");
        if(Data.FileHash(path,budget)!=cp.Inputs.TokenizerSha256) throw new InvalidDataException("Tokenizer differs.");
        var tokenizer=new TokenizerJson(path,budget.Token);
        using var file=new TensorFile(At("weights.safetensors"),cp.WeightsSha256,budget);
        var weights=Assets.LoadWeights(file,cp.Config,budget,out var head);
        OrderDisagreement oldSet,newSet;
        try
        {
            using var device=CudaDevice.Open(0);
            if(device.Info!=evaluation.Device) throw new InvalidDataException("Device mismatch.");
            var baseline=device.GetMemorySnapshot();
            GpuAdmission.RequireMemory(baseline.FreeBytes,LaptopBudget);
            using(var trainer=new CudaFullEncoderTrainer(device,cp.Config,weights,head,LaptopBudget,budget.Token))
            {
                OrderDisagreement Measure(TrainingRow[] cohort,PositionMetrics stored)
                {
                    if(cohort.Length!=64) throw new InvalidDataException("Unexpected row count.");
                    int forwards=0;
                    var scores=new double[6,3];
                    double kl=0,ce=0,range=0;
                    FullEncoderPrediction Predict(TrainingRow row)
                    {
                        budget.Check();
                        int slot=forwards%6;
                        var original=cohort[forwards/6];
                        var x=Workflow.Sequence(tokenizer,row,evaluation.MaximumTokens,false,budget,true);
                        var pred=trainer.Evaluate(x.Sequence.TokenIds,x.Sequence.MarkerPositions,row.Type,x.Target,budget.Token);
                        ce+=pred.Loss;
                        double sum=pred.Probabilities.Sum(p=>(double)p);
                        for(int j=0;j<3;j++)
                        {
                            int id=Array.FindIndex(original.Candidates,c=>c.Id==row.Candidates[j].Id);
                            if(id<0 || pred.Probabilities[j]<=0 || !double.IsFinite(sum) || Math.Abs(sum-1)>2e-5)
                                throw new InvalidDataException("Unusable semantic distribution.");
                            scores[slot,id]=pred.Probabilities[j]/sum;
                        }
                        forwards++;
                        if(slot==5)
                        {
                            double norm=0,maxRange=0;
                            for(int j=0;j<3;j++)
                            {
                                budget.Check();
                                var series=Enumerable.Range(0,6).Select(i=>scores[i,j]).ToArray();
                                norm+=Math.Exp(series.Average(p=>Math.Log(p)));
                                maxRange=Math.Max(maxRange,series.Max()-series.Min());
                            }
                            kl+=Math.Max(0,-Math.Log(norm));
                            range+=maxRange;
                        }
                        return pred;
                    }
                    var r=ScorePositions(cohort,Predict,budget);
                    if(forwards!=384 || r.Original!=stored.Original || r.SampleSha256!=stored.SampleSha256 ||
                        r.OneIdentity!=stored.OneIdentity || r.OneIdentityCorrect!=stored.OneIdentityCorrect ||
                        r.OnePosition!=stored.OnePosition || !r.CorrectByOrder.SequenceEqual(stored.CorrectByOrder) ||
                        !r.AllPositions.SequenceEqual(stored.AllPositions) || trainer.CompletedUpdates!=0)
                        throw new InvalidDataException("Independent replay did not reproduce evaluation.");
                    return new(64,forwards,kl/64,ce/forwards,range/64,r.OneIdentityCorrect,
                        r.OneIdentity-r.OneIdentityCorrect,r.OnePosition);
                }
                oldSet=Measure(rows.Where(x=>x.Split=="development" && x.Source!.Dataset==SnliSource).ToArray(),evaluation.Evaluation.Fixed);
                newSet=Measure(extra,evaluation.Evaluation.Additional);
            }
            Reclaimed(device,baseline);
        }
        finally { Assets.ClearWeights(weights); Array.Clear(head); }
        var report=new ReplayReport(args[1],cursorSha,args[6],oldSet,newSet,Environment.ProcessId);
        Data.WriteNew(Data.Within(Path.GetDirectoryName(output)!,Path.GetFileName(output)),report,ReplayJson.Default.ReplayReport);
        Console.WriteLine($"PASS {args[1]} mean KL={oldSet.MeanKl:R}/{newSet.MeanKl:R}");
        return 0;
    }
}
