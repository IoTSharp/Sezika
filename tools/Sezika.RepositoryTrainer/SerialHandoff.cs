using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

// The only supported upgrade is the pinned v5 experiment to the original-order
// FP32 implementation. The predecessor files remain under their original ID.
internal sealed record SerialParent(string Root, string ReportSha);
internal sealed record SerialLineage(string PlanSha256, string ProfileSha256, string ReportSha256,
    string CheckpointSha256, string CursorSha256, long Updates, HeadUpdateCounts Heads);

internal static partial class CorpusWorkflow
{
    private const string ParentPlanSha = "5825ac4360207ff5eb7a21211e6dfeee5b19942b55acede72a63721d72719913";
    private const string ParentProfileSha = "b697404b8ad5a6af8e81c6973150b010d2df4cb13dd74559877f9cc7b2253910";

    private static CorpusRunPlan ParentPlan(string root, RunBudget budget)
    {
        var path = Data.Within(root, "plan.json");
        if (Data.FileHash(path, budget) != ParentPlanSha)
            throw new InvalidDataException("Unrecognized v5 parent plan.");
        var p = Assets.Read(path, CorpusWorkflowJson.Default.CorpusRunPlan);
        if (p.ExecutionMode != null || p.SchemaVersion != 5 || p.Schedule != BatchSchedule || !p.ExperimentalOnly ||
            Data.FileHash(Data.Within(root,"Trainer"), budget) != p.TrainerSha256)
            throw new InvalidDataException("Parent trainer or execution policy differs.");
        return p;
    }

    private static void SameRecipe(CorpusRunPlan source, CorpusRunPlan next)
    {
        if (next.RunId == source.RunId || next.TrainerSha256 == source.TrainerSha256 ||
            next.ExecutionMode != SerialFp32Mode || next.SourceCommit == source.SourceCommit ||
            next != (source with { RunId = next.RunId, SourceCommit = next.SourceCommit,
                TrainerSha256 = next.TrainerSha256, ExecutionMode = SerialFp32Mode }) ||
            Algorithm(source) != Algorithm(next) || ExecutionManifest(source) == ExecutionManifest(next))
            throw new InvalidDataException("Serial upgrade must preserve every data, schedule, device and optimizer setting.");
    }

    internal static void PrepareSerial(string parent, string runId, string commit, string output, RunBudget budget)
    {
        budget.Check();
        var p = ParentPlan(parent,budget);
        if (commit.Length != 40 || !commit.All(char.IsAsciiHexDigit) || runId.Length is < 3 or > 64 ||
            !runId.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') ||
            Path.GetFileNameWithoutExtension(Environment.ProcessPath!) == "dotnet" || Path.Exists(output))
            throw new InvalidDataException("Require a new serial plan and an exact source commit.");
        var next = p with { RunId = runId, SourceCommit = commit, ExecutionMode = SerialFp32Mode,
            TrainerSha256 = Data.FileHash(Environment.ProcessPath!,budget) };
        SameRecipe(p,next);
        Data.WriteNew(output,next,CorpusWorkflowJson.Default.CorpusRunPlan);
        if (Plan(output,budget,out var sha) != next) throw new InvalidDataException("Plan readback mismatch.");
        Console.WriteLine($"prepared={next.RunId} plan={sha} trainer={next.TrainerSha256} manifest={ExecutionManifest(next)}");
    }

    private static (CorpusRunPlan Plan, InputIdentity Inputs, SerialLineage Lineage) AdmitParent(
        SerialParent parent, string checkpoint, CorpusRunPlan next, InputIdentity inputs, RunBudget budget)
    {
        budget.Check();
        var root = Path.GetFullPath(parent.Root);
        var p = ParentPlan(root,budget);
        SameRecipe(p,next);
        var profilePath = Data.Within(root,"profile/profile.json");
        if (Data.FileHash(profilePath,budget) != ParentProfileSha || !File.Exists(Data.Within(root,"STOP")) ||
            Path.Exists(Data.Within(root,"CANCEL")))
            throw new InvalidDataException("Parent profile or safe-stop marker invalid.");
        var old = inputs with { PlanSha256 = ParentPlanSha, BackwardManifestSha256 = ExecutionManifest(p) };
        var profile = Assets.Read(profilePath,CorpusWorkflowJson.Default.CorpusProfileReceipt);
        if (profile.Inputs != old || profile.RunId != p.RunId || profile.MaximumTokensTested != p.MaximumTokens ||
            profile.Status != "PASS_real_base_corpus_profile_only" || profile.GpuUuid != p.ExpectedGpuUuid)
            throw new InvalidDataException("Parent and new training inputs differ.");

        // Only the newest completed, independently verified stage is eligible.
        var ledger = Data.Within(root,"full/verified.tsv");
        if (new FileInfo(ledger).Length is < 1 or > 1048576) throw new InvalidDataException("Invalid ledger size.");
        string[]? last = null;
        int count = 0;
        long end = 0;
        foreach (var line in File.ReadLines(ledger).Take(1025))
        {
            budget.Check();
            var fields = line.Split('\t');
            if (++count > 1024 || fields.Length != 5 || !long.TryParse(fields[1], out long step) || step <= end ||
                fields[2] != Data.Within(root,$"full/stage-{count:D4}"))
                throw new InvalidDataException("Parent series ledger is inconsistent.");
            last = fields;
            end = step;
        }
        if (last == null || last[3] != parent.ReportSha || end >= GlobalUpdates(p) ||
            Path.GetFullPath(checkpoint) != Data.Within(last[2],$"checkpoint-{end:D10}"))
            throw new InvalidDataException("Not the pinned terminal parent checkpoint.");
        string stage = last[2];
        var reportPath = Data.Within(stage,"training-report.json");
        if (Data.FileHash(reportPath,budget) != parent.ReportSha ||
            Data.FileHash(Data.Within(stage,"run-plan.json"),budget) != ParentPlanSha ||
            File.ReadAllText(Data.Within(stage,"resources-reclaimed.txt")).Trim() !=
                "PASS_owned_buffers_modules_restored_and_context_disposed")
            throw new InvalidDataException("Parent phase has no matching completion proof.");
        var report = Assets.Read(reportPath, CorpusWorkflowJson.Default.CorpusStageReceipt);
        var cp = Assets.Read(Data.Within(checkpoint,"checkpoint.json"),TrainerJson.Default.CheckpointReceipt);
        if (report.RunId != p.RunId || report.GpuUuid != p.ExpectedGpuUuid || report.Inputs != old ||
            report.CompletedUpdates != end || report.CompletedRecords != RecordsAt(p,end) ||
            report.GlobalUpdates != GlobalUpdates(p) || report.Heads is not { } heads || heads != cp.Heads ||
            report.Status is not ("PARTIAL_safe_boundary_checkpoint_saved" or "PASS_bounded_corpus_GPU_phase_saved_only") ||
            report.CursorReceiptSha256 != last[4] || Data.FileHash(Data.Within(checkpoint,"corpus-cursor.json"),budget) != last[4] ||
            report.CheckpointReceiptSha256 != Data.FileHash(Data.Within(checkpoint,"checkpoint.json"),budget))
            throw new InvalidDataException("Parent stage receipt, active heads or cursor differ.");
        CheckBatchReport(p,report);
        return (p,old,new(ParentPlanSha,ParentProfileSha,parent.ReportSha,report.CheckpointReceiptSha256,last[4],end,heads));
    }

    internal static void CheckHandoff(string path, RunBudget budget)
    {
        CheckSerialMode(budget);
        if (Data.FileHash(path,budget) != ParentPlanSha) throw new InvalidDataException("Expected pinned v5 plan.");
        var p = Assets.Read(path,CorpusWorkflowJson.Default.CorpusRunPlan);
        var ok = p with { RunId = "serial-check", SourceCommit = new('a',40), TrainerSha256 = new('1',64),
            ExecutionMode = SerialFp32Mode };
        SameRecipe(p,ok);
        CorpusRunPlan[] changed = [ok with { Seed = 19 }, ok with { EncoderRate = p.EncoderRate * 2 },
            ok with { MaximumTokens = 4096 }, ok with { TrainRecords = p.TrainRecords - 1 },
            ok with { ExpectedGpuUuid = new('2',32) }, ok with { ModelCommit = new('0',40) },
            ok with { RunId = p.RunId }, ok with { ExecutionMode = null }, ok with { Schedule = WeightedSchedule }];
        foreach (var invalid in changed)
        {
            budget.Check();
            try { SameRecipe(p,invalid); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("Invalid serial upgrade was accepted.");
        }
        Console.WriteLine($"PASS_handoff_recipe rejected={changed.Length} gpu=NOT_RUN");
    }
}
