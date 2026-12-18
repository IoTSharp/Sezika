using System.Text.Json.Serialization;
using Sezika.Tooling;

namespace Sezika.RepositoryTrainer;

internal sealed record OutcomeChanges(int ToCorrect, int ToWrong, int ToUnstable);
internal sealed record PairedOutcomes(string From, string To, string Cohort, string SampleSha256,
    SemanticSummary Before, SemanticSummary After, OutcomeChanges FromCorrect, OutcomeChanges FromWrong,
    OutcomeChanges FromUnstable, int ImprovedRows, int RegressedRows, int ImprovedFamilies, int RegressedFamilies);
internal sealed record SemanticComparison(string Status, string ControlSha256, string TreatmentSha256,
    string GatedSha256, string NextSha256, PairedOutcomes[] Comparisons, bool DiagnosticOnly=true);

[JsonSerializable(typeof(SemanticComparison))]
internal partial class SemanticJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // Same question, same family and label across arms. Becoming unstable is a
    // separate outcome: a drop in consistently wrong answers need not be a gain.
    private static PairedOutcomes PairSemantics(string from, string to, string cohort,
        SemanticErrors first, SemanticErrors second, RunBudget budget)
    {
        static int State(SemanticItem item) => item.StablePrediction == null ? 2 :
            item.StablePrediction == item.CorrectLabel ? 0 : 1;
        budget.Check();
        if (first.Items.Length is <1 or >128 || first.Items.Length != second.Items.Length ||
            first.Positions.SampleSha256 != second.Positions.SampleSha256)
            throw new InvalidDataException("Incompatible semantic samples.");
        int improved=0, regressed=0, change=0;
        var counts=new int[3,3];
        var families=new Dictionary<string,int>(StringComparer.Ordinal);
        var seen=new HashSet<string>(StringComparer.Ordinal);
        for (int i=0; i<first.Items.Length; i++)
        {
            budget.Check();
            var a=first.Items[i];
            var b=second.Items[i];
            if (a.RecordSha256 != b.RecordSha256 || a.FamilySha256 != b.FamilySha256 ||
                a.CorrectLabel != b.CorrectLabel || !seen.Add(a.RecordSha256))
                throw new InvalidDataException("Question, label, order or family differs.");
            counts[State(a),State(b)]++;
            int delta=b.Hits-a.Hits;
            if (delta>0) improved++;
            if (delta<0) regressed++;
            change+=delta;
            families[a.FamilySha256]=families.GetValueOrDefault(a.FamilySha256)+delta;
        }
        OutcomeChanges Row(int i) => new(counts[i,0],counts[i,1],counts[i,2]);
        void Check(SemanticErrors errors, int dimension)
        {
            var expected=errors.Overall;
            int Total(int i) => dimension==0 ? counts[i,0]+counts[i,1]+counts[i,2] :
                counts[0,i]+counts[1,i]+counts[2,i];
            double macro=errors.Items.GroupBy(x=>x.FamilySha256,StringComparer.Ordinal)
                .Average(f=>(double)f.Sum(x=>x.Hits)/(6*f.Count()));
            if (expected.Rows!=seen.Count || expected.Families!=families.Count || expected.Forwards!=6*seen.Count ||
                errors.Items.Any(x=>x.Hits is <0 or >6 || x.Ties<0 || x.Ties>6-x.Hits ||
                    (State(x)==0)!=(x.Hits==6) || (State(x)==1 && (x.Hits!=0 || x.Ties!=0)) ||
                    x.Margin!=x.CorrectMean-x.StrongestWrongMean) ||
                errors.Items.Sum(x=>x.Hits)!=expected.Hits || errors.Items.Sum(x=>x.Ties)!=expected.Ties ||
                Math.Abs(macro-expected.FamilyMacroAccuracy)>1e-12 ||
                Math.Abs(errors.Items.Average(x=>x.Margin)-expected.MeanMargin)>1e-12 ||
                Total(0)!=expected.StableCorrect || Total(1)!=expected.StableWrong || Total(2)!=expected.Unstable)
                throw new InvalidDataException("Semantic outcome counts differ.");
        }
        Check(first,0);
        Check(second,1);
        if (second.Overall.Hits-first.Overall.Hits!=change) throw new InvalidDataException("Unmatched hit delta.");
        return new(from,to,cohort,first.Positions.SampleSha256,first.Overall,second.Overall,Row(0),Row(1),Row(2),
            improved,regressed,families.Values.Count(d=>d>0),families.Values.Count(d=>d<0));
    }

    internal static int CompareSemantics(string[] args)
    {
        if (args.Length!=6 || !int.TryParse(args[4],out int seconds) || seconds is <1 or >120)
            throw new ArgumentException("semantic-compare log-root previous-consistency-root output seconds cancel");
        using var budget=new RunBudget(seconds,args[5]);
        string At(string file)=>Data.Within(args[1],file);
        string Hash(string file)=>Data.FileHash(file,budget);
        string previous=Data.Within(args[2],"paired.json");
        if (Path.Exists(args[3]) || Hash(previous)!="f0605bb90be1af32a56c8125c3536caf574943e2c6421a899872d1753cbb6c17" ||
            Hash(At("dev.jsonl"))!=NextSnliSha)
            throw new InvalidDataException("Expected pinned controls, new development families and a fresh output.");
        var original=Assets.Read(previous,ConsistencyAuditJson.Default.ConsistencyComparison);
        var gated=Assets.Read(At("paired.json"),ConsistencyAuditJson.Default.ConsistencyComparison);
        if (gated is not {Status:"PASS_MATCHED_PRIVATE_GATED",QualityAccepted:false,Calibrated:false,
                Consistency:{Groups:630,Gate:not null}} || gated.ReferenceAuditSha256!=original.ReferenceAuditSha256 ||
            gated.ReferenceEvaluationSha256!=original.ReferenceEvaluationSha256 ||
            gated.ParentCursorSha256!=original.ParentCursorSha256 || gated.Progress!=original.Progress ||
            gated.Tokens!=original.Tokens || gated.Consistency.Tokens!=original.Consistency.Tokens ||
            gated.ExpandedRows!=original.ExpandedRows || gated.LogicalRows!=original.LogicalRows)
            throw new InvalidDataException("Training exposure or comparison arms differ.");
        var processes=new HashSet<(int,DateTimeOffset?)>();
        string? replayBinary=null;
        SemanticReplay Read(string arm, string evaluationSha, string audit, string cursorSha, out string digest)
        {
            budget.Check();
            string path=At(arm+".json");
            var receipt=Assets.Read(At(arm+".result.json"),ExecutionJsonContext.Default.ExecutionResult);
            digest=Hash(path);
            string log=At(arm+"/stdout.bin");
            if (receipt.StandardOutputBytes is <1 or >65536 || new FileInfo(log).Length!=receipt.StandardOutputBytes ||
                Path.GetFullPath(receipt.OutputDirectory)!=At(arm) ||
                File.ReadAllLines(log).LastOrDefault()!=$"SEMANTIC {arm} SHA={digest}")
                throw new InvalidDataException($"Report differs from {arm} process output.");
            var replay=Assets.Read(path,ReplayJson.Default.ReplayReport);
            var a=receipt.ArgumentList;
            string binary=Hash(receipt.Executable);
            replayBinary??=binary;
            if (receipt is not {Status:"PASS",CleanupStatus:"PASS",ExitCode:0,RemainingProcesses:0,
                    Processes.Length:1,OutputComplete:true,Errors.Length:0} ||
                replay.Pid!=receipt.RootPid || replay.Pid!=receipt.Processes[0].Pid || binary!=replayBinary ||
                !processes.Add((replay.Pid,receipt.Processes[0].Started)) || a.Length!=13 ||
                a[0]!="semantic-replay" || a[1]!=arm || a[6]!=evaluationSha || Hash(a[5])!=evaluationSha ||
                a[8]!=Hash(audit) || Hash(a[7])!=a[8] || Path.GetFullPath(a[9])!=path || Hash(a[12])!=NextSnliSha ||
                replay.Arm!=arm || replay.EvaluationSha256!=evaluationSha || replay.CursorSha256!=cursorSha ||
                replay.Semantics is not {NextSha256:NextSnliSha,Fixed.Overall:{Rows:64,Families:10},
                    Additional.Overall:{Rows:64,Families:64},Next.Overall:{Rows:64,Families:64}} detail ||
                detail.AuditSha256!=a[8] || Hash(path)!=digest)
                throw new InvalidDataException($"Replay identity mismatch for {arm}.");
            return detail;
        }
        var ce=Read("control",original.ReferenceEvaluationSha256,previous,
            "d89a3ebe6575df5ab79183bf4d781181ea5cb715e50a1082fc7b8d0d4a9fbf10",out var ceSha);
        var kl=Read("treatment",original.EvaluationSha256,previous,original.CursorSha256,out var klSha);
        var next=Read("gated",gated.EvaluationSha256,At("paired.json"),gated.CursorSha256,out var nextSha);
        var results=new List<PairedOutcomes>(9);
        void Compare(string left,SemanticReplay a,string right,SemanticReplay b)
        {
            results.Add(PairSemantics(left,right,"fixed",a.Fixed,b.Fixed,budget));
            results.Add(PairSemantics(left,right,"additional",a.Additional,b.Additional,budget));
            results.Add(PairSemantics(left,right,"next",a.Next,b.Next,budget));
            Console.WriteLine($"Matched {left} -> {right}, 3 x 64 rows.");
        }
        Compare("control",ce,"treatment",kl);
        Compare("control",ce,"gated",next);
        Compare("treatment",kl,"gated",next);
        var report=new SemanticComparison("PASS_PRIVATE_SEMANTIC_REPLAY",ceSha,klSha,nextSha,NextSnliSha,results.ToArray());
        string output=Path.GetFullPath(args[3]);
        Data.WriteNew(Data.Within(Path.GetDirectoryName(output)!,Path.GetFileName(output)),report,
            SemanticJson.Default.SemanticComparison);
        Console.WriteLine($"{report.Status} SHA={Hash(output)}");
        return 0;
    }
}
