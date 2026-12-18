using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record OrderDisagreement(int Rows,int Forwards,double MeanKl,double MeanCrossEntropy,
    double MeanMaxProbabilityRange,int StableCorrect,int StableWrong,int SamePosition);
internal sealed record ReplayReport(string Arm,string CursorSha256,string EvaluationSha256,
    OrderDisagreement Fixed,OrderDisagreement Additional,int Pid,bool DiagnosticOnly=true,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] SemanticReplay? Semantics=null);
internal sealed record SemanticReplay(string NextSha256,string AuditSha256,SemanticErrors Fixed,
    SemanticErrors Additional,SemanticErrors Next,OrderDisagreement NextDisagreement);
[JsonSerializable(typeof(ReplayReport))]
internal partial class ReplayJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // Read-only validation uses the original development split. No training targets
    // or gradient buffers participate in this separate score computation.
    internal static int ReplayConsistency(string[] args)
    {
        bool detailed=args[0]=="semantic-replay";
        if(args.Length!=(detailed?13:12) || (args[1] is not ("control" or "treatment") && !(detailed && args[1]=="gated")) ||
            !int.TryParse(args[10],out int seconds) || seconds is <1 or >900)
            throw new ArgumentException("consistency-replay control|treatment frozen-root dev checkpoint evaluation evaluation-sha paired paired-sha output seconds cancel (semantic-replay supports gated and requires next-dev as last argument)");
        using var budget=new RunBudget(seconds,args[11]);
        var output=Path.GetFullPath(args[9]);
        if(Path.Exists(output) || Data.FileHash(args[5],budget)!=args[6] || Data.FileHash(args[7],budget)!=args[8])
            throw new InvalidDataException("Evaluation or destination mismatch.");
        var matched=Assets.Read(args[7],ConsistencyAuditJson.Default.ConsistencyComparison);
        bool control=args[1]=="control", gated=args[1]=="gated";
        if(matched.Status!=(gated?"PASS_MATCHED_PRIVATE_GATED":"PASS_MATCHED_PRIVATE_CONSISTENCY") ||
            matched.QualityAccepted || !matched.ExperimentalOnly || matched.AdditionalSha256!=NewSnliSha ||
            (detailed && !gated && args[8]!="f0605bb90be1af32a56c8125c3536caf574943e2c6421a899872d1753cbb6c17") ||
            (gated && matched.Consistency.Gate==null) ||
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
            cp.RunId!=(control?PositionRunId:gated?GatedRunId:ConsistencyRunId) || cp.CompletedUpdates!=FinalStep ||
            (!control && (cp.WeightsSha256!=matched.WeightsSha256 || cursor.CheckpointSha256!=matched.CheckpointSha256)) ||
            cp.CorpusScheduleSha256!=ProgressDigest(cursor.Progress) || cursor.Progress!=evaluation.Progress)
            throw new InvalidDataException("Checkpoint differs.");
        var rows=BiasRows.Load(Data.Within(args[2],"rows.jsonl"),BiasPackage,budget);
        var extra=ExtraSnli(args[3],rows,budget);
        var next=detailed?ExtraSnli(args[12],rows,budget,extra):null;
        string path=Data.Within(args[2],"base/tokenizer/tokenizer.json");
        if(Data.FileHash(path,budget)!=cp.Inputs.TokenizerSha256) throw new InvalidDataException("Tokenizer differs.");
        var tokenizer=new TokenizerJson(path,budget.Token);
        using var file=new TensorFile(At("weights.safetensors"),cp.WeightsSha256,budget);
        var weights=Assets.LoadWeights(file,cp.Config,budget,out var head);
        OrderDisagreement oldSet,newSet;
        SemanticReplay? semantic=null;
        try
        {
            using var device=CudaDevice.Open(0);
            if(device.Info!=evaluation.Device) throw new InvalidDataException("Device mismatch.");
            var baseline=device.GetMemorySnapshot();
            GpuAdmission.RequireMemory(baseline.FreeBytes,LaptopBudget);
            using(var trainer=new CudaFullEncoderTrainer(device,cp.Config,weights,head,LaptopBudget,budget.Token))
            {
                OrderDisagreement Measure(TrainingRow[] cohort,PositionMetrics? stored, out SemanticErrors errors)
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
                    errors=MeasureErrors(cohort,Predict,budget);
                    var r=errors.Positions;
                    if(forwards!=384 || trainer.CompletedUpdates!=0 ||
                        (stored!=null && (r.Original!=stored.Original || r.SampleSha256!=stored.SampleSha256 ||
                        r.OneIdentity!=stored.OneIdentity || r.OneIdentityCorrect!=stored.OneIdentityCorrect ||
                        r.OnePosition!=stored.OnePosition || !r.CorrectByOrder.SequenceEqual(stored.CorrectByOrder) ||
                        !r.AllPositions.SequenceEqual(stored.AllPositions) || r.FamilyMacroAccuracy!=stored.FamilyMacroAccuracy ||
                        !r.CorrectByTargetPosition.SequenceEqual(stored.CorrectByTargetPosition))))
                        throw new InvalidDataException("Independent replay did not reproduce evaluation.");
                    return new(64,forwards,kl/64,ce/forwards,range/64,r.OneIdentityCorrect,
                        r.OneIdentity-r.OneIdentityCorrect,r.OnePosition);
                }
                oldSet=Measure(rows.Where(x=>x.Split=="development" && x.Source!.Dataset==SnliSource).ToArray(),
                    evaluation.Evaluation.Fixed,out var fixedErrors);
                newSet=Measure(extra,evaluation.Evaluation.Additional,out var additionalErrors);
                if(next!=null)
                {
                    var fresh=Measure(next,null,out var nextErrors);
                    if(nextErrors.Overall.Families!=64) throw new InvalidDataException("Missing fresh families.");
                    semantic=new(NextSnliSha,args[8],fixedErrors,additionalErrors,nextErrors,fresh);
                }
            }
            Reclaimed(device,baseline);
        }
        finally { Assets.ClearWeights(weights); Array.Clear(head); }
        var report=new ReplayReport(args[1],cursorSha,args[6],oldSet,newSet,Environment.ProcessId,Semantics:semantic);
        Data.WriteNew(Data.Within(Path.GetDirectoryName(output)!,Path.GetFileName(output)),report,ReplayJson.Default.ReplayReport);
        Console.WriteLine($"PASS {args[1]} mean KL={oldSet.MeanKl:R}/{newSet.MeanKl:R}");
        if(detailed) Console.WriteLine($"SEMANTIC {args[1]} SHA={Data.FileHash(output,budget)}");
        return 0;
    }
}
