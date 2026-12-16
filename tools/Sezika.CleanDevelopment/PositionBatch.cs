using Sezika;

namespace Sezika.RepositoryTrainer;

internal static partial class CorpusWorkflow
{
    private const string SnliSource="stanfordnlp/snli";
    private const int ForkStep=1536;
    private const string ForkCursor="5b1c8ab1ec621a6f181a57694665f503e7b0b7902f3828cc1ca9c49ddf1d83f4";
    private const string ReferenceCursor="3e47458a9acb228be5ddbc945805bb60655fe06d479cf7944c042479910e2339";

    // BackwardWeightedBatch divides by the number of expanded examples. Undo that
    // division before assigning each of the six permutations 1/6 of its row's weight.
    private static (TrainingRow Row,float Weight)[] PositionBatch(
        ReadOnlySpan<(TrainingRow Row,float Weight)> batch,RunBudget budget)
    {
        budget.Check();
        if(batch.Length is <1 or >8) throw new InvalidDataException("Expected 1..8 scheduled examples.");
        int expanded=batch.Length;
        foreach(var item in batch)
        {
            if(item.Row.Split!="train" || item.Row.Source==null || !float.IsFinite(item.Weight) ||
                item.Weight<=0 || item.Weight>1) throw new InvalidDataException("Bad training row or weight.");
            if(item.Row.Source.Dataset==SnliSource) expanded+=5;
        }
        var result=new (TrainingRow Row,float Weight)[expanded];
        int offset=0;
        float scale=(float)expanded/batch.Length;
        foreach(var item in batch)
        {
            budget.Check();
            var row=item.Row;
            if(row.Source!.Dataset!=SnliSource)
            {
                result[offset++]=(row,item.Weight*scale);
                continue;
            }
            if(row.Type!=MarkerQuestionType.Choice || row.Candidates.Length!=3 ||
                row.Candidates.Select(c=>c.Id).Distinct(StringComparer.Ordinal).Count()!=3 ||
                UniqueMaximum(row.Target,3)<0) throw new InvalidDataException("SNLI must have three distinct answers.");
            foreach(var order in Orders)
            {
                var permuted=row with { Candidates=order.Select(i=>row.Candidates[i]).ToArray(),
                    Target=order.Select(i=>row.Target[i]).ToArray() };
                result[offset++]=(permuted,item.Weight*scale/6);
            }
        }
        if(offset!=expanded) throw new InvalidDataException("Wrong permutation denominator.");
        return result;
    }

    internal static void PositionBatchChecks(RunBudget budget)
    {
        var source=new CorpusRowSource(SnliSource,"fixture","test",Data.Hash("file"),"train",1);
        var row=new TrainingRow("row",Data.Hash("family"),"state","train","en",MarkerQuestionType.Choice,
            "context","question",[new("x","X"),new("y","Y"),new("z","Z")],[0,1,0],Data.Hash("row"),1){Source=source};
        var tiny=PositionBatch([(row,1f)],budget);
        if(tiny.Length!=6 || tiny.Any(x=>x.Weight!=1f)) throw new InvalidDataException("Single row scaling.");
        var other=row with {RecordId="other",Source=source with {Dataset="AmazonScience/massive"}};
        var mixed=PositionBatch([(row,1f),(other,.25f)],budget);
        if(mixed.Length!=7 || mixed[^1].Row!=other || mixed[^1].Weight/7!=.125f ||
            Math.Abs(mixed.Take(6).Sum(x=>(double)x.Weight/7)-.5)>1e-7 ||
            mixed.Take(6).Select(x=>string.Concat(x.Row.Candidates.Select(c=>c.Id))).Distinct().Count()!=6 ||
            mixed.Take(6).Any(x=>x.Row.Candidates[UniqueMaximum(x.Row.Target,3)].Id!="y") ||
            !PositionBatch([(other,.25f),(other,1f)],budget).Select(x=>x.Weight).SequenceEqual([.25f,1f]))
            throw new InvalidDataException("Order, target or logical mean lost.");
        void Reject(TrainingRow bad)
        {
            try { PositionBatch([(bad,1f)],budget); }
            catch(InvalidDataException) { return; }
            throw new InvalidDataException("Invalid training example admitted.");
        }
        Reject(row with {Split="development"});
        Reject(row with {Candidates=[row.Candidates[0],row.Candidates[0],row.Candidates[1]]});
        Reject(row with {Target=[0,.5f,.5f]});
        Console.WriteLine("PASS six-order gradient normalization, stable semantic IDs, short batch and split guards.");
    }
}
