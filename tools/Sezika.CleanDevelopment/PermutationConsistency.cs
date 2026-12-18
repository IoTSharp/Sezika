using System.Diagnostics;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record Consensus(float[][] Targets,double Divergence,double Entropy,bool CorrectFirst);
internal sealed record LabelGate(int Enabled,int Disabled);
internal sealed record ConsistencyStats(int Groups,int Forwards,int Tokens,double Seconds,double MeanDivergence,
    double WeightedPenalty,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] LabelGate? Gate=null);

internal static partial class CorpusWorkflow
{
    private const string ConsistencyRunId="bias-v5-snli-six-kl1-from-1536-v1";
    private const string GatedRunId="bias-v5-snli-six-kl1-correct-first-from-1536-v1";

    // For each semantic ID, sum log probabilities across all six positions/orders.
    // The normalized geometric mean minimizes mean KL(q || p_i). At this optimum
    // the derivative through q vanishes on the simplex. Each logit receives p_i-q.
    private static Consensus Align(TrainingRow[] variants,float[][] probs,RunBudget budget)
    {
        budget.Check();
        if(variants.Length!=6 || probs.Length!=6)
            throw new InvalidDataException("Expected six complete permutations.");
        var first=variants[0];
        var map=new int[6,3];
        var seen=new HashSet<int>();
        var logs=new double[3];
        for(int i=0;i<6;i++)
        {
            budget.Check();
            var row=variants[i];
            var p=probs[i];
            if(row is not {Split:"train",Type:MarkerQuestionType.Choice,Candidates.Length:3,Target.Length:3} ||
                row.RecordId!=first.RecordId || row.State!=first.State || row.Instruction!=first.Instruction ||
                row.Family!=first.Family || row.Language!=first.Language ||
                p.Length!=3 || p.Any(v=>!float.IsFinite(v) || v<=0 || v>1) ||
                Math.Abs(p.Sum(v=>(double)v)-1)>2e-5 || row.Target.Any(t=>t is not (0f or 1f)) ||
                row.Target.Count(t=>t==1f)!=1)
                throw new InvalidDataException("Inconsistent example, target or probability.");
            double total=p.Sum(v=>(double)v);
            int mask=0,code=0;
            for(int j=0;j<3;j++)
            {
                var c=row.Candidates[j];
                int k=Array.FindIndex(first.Candidates,x=>x.Id==c.Id);
                if(k<0 || (mask&(1<<k))!=0 || string.IsNullOrWhiteSpace(c.Id) ||
                    first.Candidates[k]!=c || row.Target[j]!=first.Target[k])
                    throw new InvalidDataException("Candidate ID, text or label changed.");
                map[i,j]=k;
                mask|=1<<k;
                code=code*3+k;
                logs[k]+=Math.Log(p[j]/total);
            }
            if(mask!=7 || !seen.Add(code)) throw new InvalidDataException("Duplicate permutation.");
        }
        var geo=logs.Select(x=>Math.Exp(x/6)).ToArray();
        double z=geo.Sum();
        if(!double.IsFinite(z) || z<=0 || z>1+1e-12)
            throw new ArithmeticException("Invalid consensus normalization.");
        var q=geo.Select(x=>x/z).ToArray();
        var targets=new float[6][];
        for(int i=0;i<6;i++)
        {
            budget.Check();
            targets[i]=[(float)q[map[i,0]],(float)q[map[i,1]],(float)q[map[i,2]]];
        }
        // Compare in the same FP32 representation used in the local targets.
        // The first order is arbitrary. The label follows its semantic ID.
        bool correct=UniqueMaximum(targets[0],3)==Array.IndexOf(first.Target,1f);
        return new(targets,Math.Max(0,-Math.Log(z)),-q.Sum(v=>v*Math.Log(v)),correct);
    }

    private sealed class ConsistencyTotals(bool gated=false)
    {
        private int groups,forwards,tokens,enabled;
        private double seconds,divergence,penalty;

        internal ConsistencyStats Report(int updates) =>
            new(groups,forwards,tokens,seconds,groups==0?0:divergence/groups,updates==0?0:penalty/updates,
                gated?new(enabled,groups-enabled):null);

        // Only the private training branch calls this. Evaluate every member of
        // a group at the exact pre-update weights and remap q into local order.
        // 2 CE((y+q)/2,p) - H(q) = CE(y,p) + KL(q||p).
        internal double Prepare((TrainingRow Row,float Weight)[] items,FullEncoderExample[] examples,
            float[] weights,CudaFullEncoderTrainer trainer,RunBudget budget)
        {
            budget.Check();
            if(items.Length is <1 or >48 || items.Length!=examples.Length || items.Length!=weights.Length)
                throw new InvalidDataException("Invalid logical batch expansion.");
            var timer=Stopwatch.StartNew();
            double subtract=0;
            for(int offset=0;offset<items.Length;offset++)
            {
                budget.Check();
                if(items[offset].Row.Source?.Dataset!=SnliSource) continue;
                if(offset+6>items.Length) throw new InvalidDataException("Incomplete SNLI group.");
                var rows=new TrainingRow[6];
                var probabilities=new float[6][];
                float weight=weights[offset];
                for(int i=0;i<6;i++)
                {
                    budget.Check();
                    int index=offset+i;
                    rows[i]=items[index].Row;
                    var x=examples[index];
                    if(rows[i].Split!="train" || rows[i].Source?.Dataset!=SnliSource ||
                        x.Type!=MarkerQuestionType.Choice || !x.Target.SequenceEqual(rows[i].Target) ||
                        !float.IsFinite(weight) || weight<=0 || weights[index]!=weight)
                        throw new InvalidDataException("Expected equal-weight SNLI training orders.");
                    probabilities[i]=trainer.Evaluate(x.Ids,x.Markers,x.Type,x.Target,budget.Token).Probabilities;
                    forwards++;
                    tokens+=x.Ids.Length;
                }
                var consensus=Align(rows,probabilities,budget);
                groups++;
                divergence+=consensus.Divergence;
                // Hold the binary decision fixed for this update. A wrong or tied
                // consensus keeps all six hard targets and their original weights.
                if(gated && !consensus.CorrectFirst)
                {
                    offset+=5;
                    continue;
                }
                enabled++;
                for(int i=0;i<6;i++)
                {
                    int index=offset+i;
                    var x=examples[index];
                    var q=consensus.Targets[i];
                    float[] target=[(x.Target[0]+q[0])*.5f,(x.Target[1]+q[1])*.5f,(x.Target[2]+q[2])*.5f];
                    examples[index]=x with {Target=target};
                    weights[index]=2*weight;
                }
                double factor=6d*weight/items.Length;
                penalty+=factor*consensus.Divergence;
                subtract+=factor*consensus.Entropy;
                offset+=5;
            }
            seconds+=timer.Elapsed.TotalSeconds;
            return subtract;
        }
    }
}
