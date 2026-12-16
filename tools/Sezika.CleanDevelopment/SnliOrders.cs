using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record SnliOrders(int Updates,string EvaluationSha256,string CursorSha256,string SampleSha256,
    int Rows,int Forwards,int[] OriginalPositions,int[] AllPositions,int[] CorrectByOrder,
    int OneIdentity,int OnePosition,int MeanCorrect,int MeanTies,bool DiagnosticOnly=true);

[JsonSerializable(typeof(SnliOrders))]
internal partial class OrdersJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // Each element maps position -> original candidate. First two reproduce the frozen evaluator.
    private static readonly int[][] Orders=[[0,1,2],[1,2,0],[2,0,1],[0,2,1],[1,0,2],[2,1,0]];

    private static (int[] Positions,int[] Identities,int Mean) ResolveOrders(float[][] predictions,RunBudget budget)
    {
        if(predictions.Length!=6) throw new InvalidDataException("Expected all six orders.");
        var positions=new int[6];
        var identities=new int[6];
        var sums=new double[3];
        for(int i=0;i<6;i++)
        {
            budget.Check();
            int position=UniqueMaximum(predictions[i],3);
            positions[i]=position;
            identities[i]=position<0 ? -1 : Orders[i][position];
            for(int j=0;j<3;j++) sums[Orders[i][j]]+=predictions[i][j];
        }
        return (positions,identities,UniqueMaximum(sums.Select(x=>(float)(x/6)).ToArray(),3));
    }

    internal static void OrderChecks(RunBudget budget)
    {
        budget.Check();
        var first=ResolveOrders(Orders.Select(_=>new[]{1f,0f,0f}).ToArray(),budget);
        var fixedId=ResolveOrders(Orders.Select(p=>p.Select(i=>i==1?1f:0f).ToArray()).ToArray(),budget);
        if(Orders.Select(p=>string.Join(",",p)).Distinct().Count()!=6 ||
            first.Mean!=-1 || first.Positions.Any(i=>i!=0) || first.Identities.Distinct().Count()!=3 ||
            fixedId.Mean!=1 || fixedId.Identities.Any(i=>i!=1) || fixedId.Positions.Distinct().Count()!=3)
            throw new InvalidDataException("SNLI position or ID mapping failed.");
        Console.WriteLine("PASS all six SNLI orders, fixed position, fixed identity and tied mean.");
    }

    private static SnliOrders InspectOrders(TrainingRow[] rows,CudaFullEncoderTrainer model,TokenizerJson tokenizer,
        BiasResult evaluation,string sha,RunBudget budget)
    {
        const string source="stanfordnlp/snli";
        var cohort=rows.Where(r=>r.Split=="development" && r.Source!.Dataset==source).ToArray();
        if(cohort.Length!=64 || evaluation is not {ExperimentalOnly:true,QualityAccepted:false,Calibrated:false} ||
            evaluation.BinarySha256!=FrozenExe || evaluation.Inputs.BackwardManifestSha256!=CudaFullEncoderTrainer.BackwardManifestSha256)
            throw new InvalidDataException("Expected frozen private SNLI development run.");
        var original=new List<Observation>();
        int[] initial=new int[4],all=new int[4],correct=new int[6];
        int samePosition=0,sameIdentity=0,meanCorrect=0,meanTies=0;
        foreach(var row in cohort)
        {
            budget.Check();
            if(row.Type!=MarkerQuestionType.Choice || row.Candidates.Length!=3 || UniqueMaximum(row.Target,3)<0)
                throw new InvalidDataException("Unexpected SNLI labels.");
            var scores=new FullEncoderPrediction[6];
            for(int i=0;i<Orders.Length;i++)
            {
                budget.Check();
                var order=Orders[i];
                var variant=row with {Candidates=order.Select(j=>row.Candidates[j]).ToArray(),
                    Target=order.Select(j=>row.Target[j]).ToArray()};
                var x=Workflow.Sequence(tokenizer,variant,evaluation.MaximumTokens,false,budget,true);
                scores[i]=model.Evaluate(x.Sequence.TokenIds,x.Sequence.MarkerPositions,row.Type,x.Target,budget.Token);
            }
            original.Add(new(new(source,row,Data.Hash(row.RecordId)),scores[0],scores[1]));
            var (positions,ids,mean)=ResolveOrders(scores.Select(x=>x.Probabilities).ToArray(),budget);
            int truth=UniqueMaximum(row.Target,3);
            initial[positions[0]<0?3:positions[0]]++;
            for(int i=0;i<6;i++)
            {
                all[positions[i]<0?3:positions[i]]++;
                if(ids[i]==truth) correct[i]++;
            }
            if(positions[0]>=0 && positions.All(x=>x==positions[0])) samePosition++;
            if(ids[0]>=0 && ids.All(x=>x==ids[0])) sameIdentity++;
            if(mean==truth) meanCorrect++;
            if(mean<0) meanTies++;
            if(original.Count==1 || original.Count%16==0) Console.WriteLine($"SNLI six orders={original.Count}/64");
        }
        if(Summarize(source,"Choice",null,original,budget)!=evaluation.Choices.Single(c=>c.Source==source) ||
            model.CompletedUpdates!=0 || all.Sum()!=384 || initial.Sum()!=64)
            throw new InvalidDataException("Two-order readback, denominator or inference state differs.");
        return new(evaluation.InitialUpdates,sha,evaluation.CursorSha256!,Data.Hash(string.Join("\n",cohort.Select(x=>x.RecordId))),
            cohort.Length,all.Sum(),initial,all,correct,sameIdentity,samePosition,meanCorrect,meanTies);
    }
}
