using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

// Only pinned upgrades are admitted. Existing predecessor files retain their ID.
internal sealed record SerialParent(string Root, string ReportSha, bool Ordered = false);
internal sealed record SerialLineage(string PlanSha256, string ProfileSha256, string ReportSha256,
    string CheckpointSha256, string CursorSha256, long Updates, HeadUpdateCounts Heads);

internal static partial class CorpusWorkflow
{
    private const string ParentPlanSha = "5825ac4360207ff5eb7a21211e6dfeee5b19942b55acede72a63721d72719913";
    private const string ParentProfileSha = "b697404b8ad5a6af8e81c6973150b010d2df4cb13dd74559877f9cc7b2253910";
    private const string SerialPlanSha = "898df1d5c94346f6b7ad4490b7782195eb39d6a41c770e5e636700ffc9065f2c";
    private const string SerialProfileSha = "8ff94e737738ecbd125fa64ae32991be204a3a72a80f9f7885b05f27b6bc4baa";
    private const string SerialTrainerSha = "d6143e234f8131ae4a7581f745a4089994465e3f65d09d1fba0a5d4e6c5cbd80";

    private static CorpusRunPlan ReadParentPlan(string path, RunBudget budget, bool ordered)
    {
        using var pin = File.OpenRead(path);
        if (Data.FileHash(path, budget) != (ordered ? SerialPlanSha : ParentPlanSha))
            throw new InvalidDataException("Unrecognized v5 parent plan.");
        var p = Assets.Read(path, CorpusWorkflowJson.Default.CorpusRunPlan);
        if (p.ExecutionMode != (ordered ? SerialFp32Mode : null) || p.SchemaVersion != 5 ||
            p.Schedule != BatchSchedule || !p.ExperimentalOnly || p.SourceManifestSha256 != null ||
            (ordered && p.TrainerSha256 != SerialTrainerSha))
            throw new InvalidDataException("Parent execution policy differs.");
        return p;
    }

    private static CorpusRunPlan ParentPlan(string root, RunBudget budget, bool ordered)
    {
        var p = ReadParentPlan(Data.Within(root, "plan.json"), budget, ordered);
        if (Data.FileHash(Data.Within(root,"Trainer"), budget) != p.TrainerSha256)
            throw new InvalidDataException("Parent trainer or execution policy differs.");
        return p;
    }

    private static void SameRecipe(CorpusRunPlan source, CorpusRunPlan next, bool ordered)
    {
        // The first transition changes kernels. The second changes grouping
        // and memory use with the same PTX, without changing the physical cursor.
        string mode = ordered ? OrderedFp32Mode : SerialFp32Mode;
        if (next.RunId == source.RunId || next.TrainerSha256 == source.TrainerSha256 ||
            source.ExecutionMode != (ordered ? SerialFp32Mode : null) ||
            next.ExecutionMode != mode || next.SourceCommit == source.SourceCommit ||
            next != (source with { RunId = next.RunId, SourceCommit = next.SourceCommit,
                TrainerSha256 = next.TrainerSha256, ExecutionMode = mode,
                SourceManifestSha256 = ordered ? next.SourceManifestSha256 : null }) ||
            Algorithm(source) != Algorithm(next) || (ExecutionManifest(source) == ExecutionManifest(next)) != ordered)
            throw new InvalidDataException("FP32 upgrade must preserve every data, schedule, device and optimizer setting.");
    }

    internal static void PrepareSerial(string parent, string runId, string commit, string output, RunBudget budget,
        string? sourceManifest = null)
    {
        budget.Check();
        bool ordered = sourceManifest != null;
        var p = ParentPlan(parent,budget,ordered);
        if (commit.Length != 40 || !commit.All(char.IsAsciiHexDigit) || runId.Length is < 3 or > 64 ||
            !runId.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') ||
            Path.GetFileNameWithoutExtension(Environment.ProcessPath!) == "dotnet" || Path.Exists(output) ||
            (sourceManifest != null && new FileInfo(sourceManifest).Length is < 1 or > 134217728))
            throw new InvalidDataException("Require a new plan, exact source commit and bounded build manifest for ordered mode.");
        var next = p with { RunId = runId, SourceCommit = commit, ExecutionMode = ordered ? OrderedFp32Mode : SerialFp32Mode,
            SourceManifestSha256 = sourceManifest == null ? null : Data.FileHash(sourceManifest, budget),
            TrainerSha256 = Data.FileHash(Environment.ProcessPath!,budget) };
        SameRecipe(p,next,ordered);
        Data.WriteNew(output,next,CorpusWorkflowJson.Default.CorpusRunPlan);
        if (Plan(output,budget,out var sha) != next) throw new InvalidDataException("Plan readback mismatch.");
        if (ordered) Console.WriteLine($"ordered_plan source_manifest={next.SourceManifestSha256}");
        Console.WriteLine($"prepared={next.RunId} plan={sha} trainer={next.TrainerSha256} manifest={ExecutionManifest(next)}");
    }

    private static (CorpusRunPlan Plan, InputIdentity Inputs, SerialLineage Lineage) AdmitParent(
        SerialParent parent, string checkpoint, CorpusRunPlan next, InputIdentity inputs, RunBudget budget)
    {
        budget.Check();
        var root = Path.GetFullPath(parent.Root);
        var p = ParentPlan(root,budget,parent.Ordered);
        SameRecipe(p,next,parent.Ordered);
        string planSha = parent.Ordered ? SerialPlanSha : ParentPlanSha;
        string profileSha = parent.Ordered ? SerialProfileSha : ParentProfileSha;
        var profilePath = Data.Within(root,"profile/profile.json");
        if (Data.FileHash(profilePath,budget) != profileSha || !File.Exists(Data.Within(root,"STOP")) ||
            Path.Exists(Data.Within(root,"CANCEL")))
            throw new InvalidDataException("Parent profile or safe-stop marker invalid.");
        var old = inputs with { PlanSha256 = planSha, BackwardManifestSha256 = ExecutionManifest(p) };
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
            (parent.Ordered && Path.Exists(Data.Within(root, $"full/stage-{count+1:D4}"))) ||
            Path.GetFullPath(checkpoint) != Data.Within(last[2],$"checkpoint-{end:D10}"))
            throw new InvalidDataException("Not the pinned terminal parent checkpoint.");
        string stage = last[2];
        var reportPath = Data.Within(stage,"training-report.json");
        if (Data.FileHash(reportPath,budget) != parent.ReportSha ||
            Data.FileHash(Data.Within(stage,"run-plan.json"),budget) != planSha ||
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
        return (p,old,new(planSha,profileSha,parent.ReportSha,report.CheckpointReceiptSha256,last[4],end,heads));
    }

    internal static void CheckHandoff(string path, RunBudget budget, bool ordered = false)
    {
        CheckSerialMode(budget);
        var p = ReadParentPlan(path,budget,ordered);
        var ok = p with { RunId = ordered ? "ordered-check" : "serial-check", SourceCommit = new('a',40),
            TrainerSha256 = new('1',64), ExecutionMode = ordered ? OrderedFp32Mode : SerialFp32Mode,
            SourceManifestSha256 = ordered ? new string('b',64) : null };
        SameRecipe(p,ok,ordered);
        if (ordered) CheckOrderedMode(p,ok,budget);
        CorpusRunPlan[] changed = [ok with { Seed = 19 }, ok with { EncoderRate = p.EncoderRate * 2 },
            ok with { MaximumTokens = 4096 }, ok with { TrainRecords = p.TrainRecords - 1 },
            ok with { ExpectedGpuUuid = new('2',32) }, ok with { ModelCommit = new('0',40) },
            ok with { RunId = p.RunId }, ok with { ExecutionMode = null }, ok with { Schedule = WeightedSchedule }];
        foreach (var invalid in changed)
        {
            budget.Check();
            try { SameRecipe(p,invalid,ordered); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("Invalid serial upgrade was accepted.");
        }
        Console.WriteLine($"PASS_handoff_recipe rejected={changed.Length} gpu=NOT_RUN");
    }
}
