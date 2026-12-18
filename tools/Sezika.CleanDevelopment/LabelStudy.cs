using System.Diagnostics;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record LabelDistribution(int Rows, int Families, int[][] TargetPosition);
internal sealed record Exposure(int Updates, LabelDistribution Training);
internal sealed record ScheduleLabels(int Seed, bool Balanced, string OrderSha256, Exposure[] Prefixes);
internal sealed record LabelInputs(string PackageSha256, string PreviousSha256, string NextSha256,
    LabelDistribution[] Development, ScheduleLabels[] Schedules);
internal sealed record LabelCohort(LabelMatrix Matrix, SemanticErrors Errors);
internal sealed record LabelPoint(int Updates, LabelCohort Fixed, LabelCohort Additional, LabelCohort Next);
internal sealed record FactorDetails(int CandidateSeed, SourceGradient[] Gradients, double GradientSeconds);
internal sealed record LabelTrace(int Seed, string Recipe, string PreviousSha256, string NextSha256,
    LabelMatrix PreUpdate, int ExtraTokens, double ProbeSeconds, LabelPoint[] Points,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] FactorDetails? Factors=null);

[JsonSerializable(typeof(LabelInputs))]
[JsonSerializable(typeof(LabelPoint))]
internal partial class LabelJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    private static LabelDistribution Distribution(TrainingRow[] rows, string split, RunBudget budget)
    {
        if (rows.Length is <1 or >2048) throw new InvalidDataException("Unexpected SNLI population.");
        int[][] table=[new int[3],new int[3],new int[3]];
        var families=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            budget.Check();
            if (row.Split!=split || row.Source?.Dataset!=SnliSource || row.Candidates.Length!=3 ||
                row.Candidates.Select(SnliClass).Distinct().Count()!=3 ||
                row.Target.Any(t=>t is not (0f or 1f)) || row.Target.Count(t=>t==1f)!=1)
                throw new InvalidDataException("Expected distinct SNLI classes and one-hot targets.");
            int pos=UniqueMaximum(row.Target,3);
            table[SnliClass(row.Candidates[pos])][pos]++;
            families.Add(row.Family);
        }
        return new(rows.Length,families.Count,table);
    }

    internal static int LabelInventory(string[] args)
    {
        if (args.Length!=7 || !int.TryParse(args[5],out int seconds) || seconds is <1 or >300)
            throw new ArgumentException("label-inventory rows previous-dev next-dev output seconds cancel");
        using var budget=new RunBudget(seconds,args[6]);
        var rows=BiasRows.Load(args[1],BiasPackage,budget);
        var extra=ExtraSnli(args[2],rows,budget);
        var next=ExtraSnli(args[3],rows,budget,extra);
        var original=rows.Where(r=>r.Split=="development" && r.Source!.Dataset==SnliSource).ToArray();
        var dev=new[]{original,extra,next}.Select(r=>Distribution(r,"development",budget)).ToArray();
        var schedules=new List<ScheduleLabels>(4);
        var ids=rows.Where(r=>r.Split=="train").Select(r=>r.RecordId).ToHashSet(StringComparer.Ordinal);
        foreach (int seed in new[]{17,29})
        {
            var reference=BiasSchedule.Build(rows,"sqrt",budget,seed);
            foreach (bool balanced in new[]{false,true})
            {
                budget.Check();
                var stream=balanced?BiasSchedule.Build(rows,"sqrt",budget,seed,true):reference;
                if (stream.Length!=BiasRows.Train || ids.Count!=stream.Length ||
                    !ids.SetEquals(stream.Select(x=>x.Row.RecordId))) throw new InvalidDataException("Exposure changed.");
                for (int i=0;i<stream.Length;i++)
                {
                    budget.Check();
                    if (stream[i].Row.Source!.Dataset!=reference[i].Row.Source!.Dataset ||
                        (stream[i].Row.Source!.Dataset!=SnliSource && (stream[i].Row.RecordId!=reference[i].Row.RecordId ||
                        stream[i].Weight!=reference[i].Weight)))
                        throw new InvalidDataException("Non-SNLI exposure changed.");
                    if ((i+1)%4096==0) Console.WriteLine($"Verified {i+1}/{stream.Length} records.");
                }
                string order=Data.Hash(string.Join("\n",stream.Select(x=>x.Row.RecordId)));
                if (seed==17 && !balanced && order!="42511eef61da336a06093ff4f5141a9d7745907acf85135b35d2d4f4781ecaed")
                    throw new InvalidDataException("Original seed-17 order changed.");
                var counts=new List<Exposure>();
                foreach (int step in new[]{1,16,64,128,768,ForkStep,FinalStep})
                {
                    budget.Check();
                    var snli=stream.Take(8*step).Select(x=>x.Row).Where(x=>x.Source!.Dataset==SnliSource).ToArray();
                    counts.Add(new(step,Distribution(snli,"train",budget)));
                }
                schedules.Add(new(seed,balanced,order,counts.ToArray()));
            }
        }
        if (schedules.Select(s=>s.OrderSha256).Distinct().Count()!=4 ||
            schedules.Any(s=>s.Prefixes[^1].Training.Rows!=2048)) throw new InvalidDataException("Schedule collision.");
        var output=Path.GetFullPath(args[4]);
        Data.WriteNew(Data.Within(Path.GetDirectoryName(output)!,Path.GetFileName(output)),
            new LabelInputs(BiasPackage,NewSnliSha,NextSnliSha,dev,schedules.ToArray()),LabelJson.Default.LabelInputs);
        Console.WriteLine($"PASS label inventory {Data.FileHash(output,budget)}");
        return 0;
    }

    // d[-(1-p)^2 log(p)]/d CE = (1-p)^2 - 2 p (1-p) log(p).
    // Normalize the gradient to the original CE weight at p=1/3.
    private static (double Factor,double Loss) Focal(double p)
    {
        if (!(p>0 && p<=1)) throw new InvalidDataException("Bad target probability.");
        double z=4d/9*(1+Math.Log(3)), u=1-p;
        return ((u*u-2*p*u*Math.Log(p))/z,-u*u*Math.Log(p)/z);
    }

    internal static void LabelStudyChecks(RunBudget budget)
    {
        if (Math.Abs(Focal(1d/3).Factor-1)>1e-12 || Focal(.05).Factor<=Focal(.9).Factor)
            throw new InvalidDataException("Unexpected focal weighting.");
        foreach (double p in new[]{.01,.2,1d/3,.7,.95})
        {
            budget.Check();
            const double h=1e-5;
            double c=-Math.Log(p);
            double Loss(double ce)=>ce*Math.Pow(1-Math.Exp(-ce),2)/(4d/9*(1+Math.Log(3)));
            if (Math.Abs((Loss(c+h)-Loss(c-h))/(2*h)-Focal(p).Factor)>1e-8 ||
                Math.Abs(Loss(c)-Focal(p).Loss)>1e-12) throw new InvalidDataException("Focal derivative differs.");
        }
        Console.WriteLine("PASS focal derivative and scaling at five probabilities.");
    }

    private sealed class LabelStudy
    {
        private readonly int seed;
        private readonly string recipe;
        private readonly RunBudget budget;
        private readonly TrainingRow[][] cohorts;
        private readonly LabelCounter counter;
        private readonly List<LabelPoint> points=[];
        private readonly List<SourceGradient> gradients=[];
        private readonly int candidateSeed;
        private double gradientSeconds;
        private int extraTokens;
        private double probeSeconds;

        internal LabelStudy(int seed,string recipe,TrainingRow[] rows,string previous,string next,RunBudget budget,
            int candidateSeed=0)
        {
            this.seed=seed;
            this.candidateSeed=candidateSeed;
            this.recipe=recipe;
            this.budget=budget;
            var extra=ExtraSnli(previous,rows,budget);
            cohorts=[rows.Where(r=>r.Split=="development" && r.Source!.Dataset==SnliSource).ToArray(),
                extra,ExtraSnli(next,rows,budget,extra)];
            if (cohorts.Any(g=>g.Length!=64)) throw new InvalidDataException("Incomplete development groups.");
            counter=new(2048,budget);
        }

        internal int Profile((TrainingRow Row,float Weight)[] stream,Func<TrainingRow,FullEncoderExample> encode)
        {
            int max=0,groups=0;
            foreach (var row in stream.Select(x=>x.Row).Where(r=>r.Source!.Dataset==SnliSource)
                .Concat(cohorts.SelectMany(c=>c)))
            {
                budget.Check();
                if (++groups>2048+192) throw new InvalidDataException("SNLI input bound.");
                foreach (var order in Orders)
                {
                    var v=row with {Candidates=order.Select(i=>row.Candidates[i]).ToArray(),
                        Target=order.Select(i=>row.Target[i]).ToArray()};
                    max=Math.Max(max,encode(v).Ids.Length);
                }
                if (groups%512==0) Console.WriteLine($"Profiled {groups}/2240 SNLI groups.");
            }
            if (groups!=2240) throw new InvalidDataException("SNLI profile incomplete.");
            return max;
        }

        internal double BeforeUpdate(ReadOnlySpan<(TrainingRow Row,float Weight)> batch,
            (TrainingRow Row,float Weight)[] actual,CudaFullEncoderTrainer trainer,
            Func<TrainingRow,FullEncoderExample> encode,float[] weights,int limit)
        {
            var expanded=recipe=="single"?PositionBatch(batch,budget):actual;
            double correction=0;
            for (int i=0;i<expanded.Length;i++)
            {
                budget.Check();
                var row=expanded[i].Row;
                if (row.Source!.Dataset!=SnliSource) continue;
                var x=encode(row);
                if (row.Split!="train" || x.Ids.Length>limit) throw new InvalidDataException("Bad training probe.");
                var prediction=trainer.Evaluate(x.Ids,x.Markers,x.Type,x.Target,budget.Token);
                counter.Observe(row,prediction);
                extraTokens=checked(extraTokens+x.Ids.Length);
                if (recipe!="focal") continue;
                var term=Focal(prediction.Probabilities[UniqueMaximum(x.Target,3)]);
                double original=weights[i];
                weights[i]=(float)(term.Factor*original);
                if (weights[i]<=0 || !float.IsFinite(weights[i])) throw new InvalidDataException("Invalid focal scale.");
                correction+=(weights[i]*prediction.Loss-original*term.Loss)/actual.Length;
            }
            return correction;
        }

        internal void Probe(int step,(TrainingRow Row,float Weight)[] batch,FullEncoderExample[] examples,
            float[] weights,CudaFullEncoderTrainer trainer)
        {
            if (candidateSeed==0 || step is <1 or >16) throw new InvalidDataException("Invalid probe range.");
            var timer=Stopwatch.StartNew();
            var sample=ProbeSources(step,batch,examples,weights,trainer,budget);
            if(sample!=null) gradients.Add(sample);
            gradientSeconds+=timer.Elapsed.TotalSeconds;
        }

        internal void Measure(int step,CudaFullEncoderTrainer trainer,Func<TrainingRow,FullEncoderExample> encode,int limit)
        {
            budget.Check();
            if (points.Count>=(candidateSeed==0?5:16) || step!=trainer.CompletedUpdates)
                throw new InvalidDataException("Invalid probe step.");
            var timer=Stopwatch.StartNew();
            var heads=trainer.CompletedHeadUpdates;
            LabelCohort Score(TrainingRow[] group)
            {
                var counts=new LabelCounter(64,budget);
                var errors=MeasureErrors(group,r=>
                {
                    budget.Check();
                    var x=encode(r);
                    if (x.Ids.Length>limit || r.Split!="development") throw new InvalidDataException("Bad development probe.");
                    return trainer.Evaluate(x.Ids,x.Markers,x.Type,x.Target,budget.Token);
                },budget,counts.Observe);
                var matrix=counts.Finish();
                if (matrix.Rows!=64 || matrix.Votes[0][0]+matrix.Votes[1][1]+matrix.Votes[2][2]!=errors.Overall.Hits)
                    throw new InvalidDataException("Label matrix and order results disagree.");
                return new(matrix,errors);
            }
            var point=new LabelPoint(step,Score(cohorts[0]),Score(cohorts[1]),Score(cohorts[2]));
            if (heads!=trainer.CompletedHeadUpdates || step!=trainer.CompletedUpdates) throw new InvalidDataException("Probe updated model.");
            points.Add(point);
            probeSeconds+=timer.Elapsed.TotalSeconds;
            Console.WriteLine($"SNLI step={step} hits={point.Fixed.Errors.Overall.Hits}/{point.Additional.Errors.Overall.Hits}/{point.Next.Errors.Overall.Hits}");
        }

        internal LabelTrace Report(int expected)
        {
            var matrix=counter.Finish();
            if (matrix.Rows!=expected) throw new InvalidDataException("Missing pre-update probes.");
            return new(seed,recipe,NewSnliSha,NextSnliSha,matrix,extraTokens,probeSeconds,points.ToArray(),
                candidateSeed==0?null:new(candidateSeed,gradients.ToArray(),gradientSeconds));
        }
    }
}
