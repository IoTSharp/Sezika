using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record AuditOverlap(int SplitOverlap, long AffectedDevelopmentRows);
internal sealed record UnicodeReport(string Status, string CorpusManifestSha256, string CorpusBindingsSha256,
    string LengthReportSha256, string SourcePolicySha256, string TokenizerSha256, string SequenceEncoding,
    int MaximumTokens, int ShardEofs, long Physical, long Excluded, long Train, long Development,
    AuditOverlap Family, AuditOverlap NormalizedState, AuditOverlap OriginalTokenSequence,
    string StateKeyMethod, string StateOverlapFileSha256, bool CompleteUnicodeScan);

internal sealed record CleanReport(string Status, string RunId, InputIdentity Inputs, long Updates,
    string CursorSha256, string CheckpointSha256, string WeightsSha256, string GpuUuid,
    int ProcessId, DateTime ProcessStartUtc, string SampleSha256, long DevelopmentRecords, int SampleRows,
    double SourceMacroCrossEntropy, double SourceMacroUniformCrossEntropy, DiagnosticGroup[] Sources,
    DiagnosticGroup[] Slices, bool QualityAccepted, bool Calibrated,
    string TrainerSha256, string EvaluatorSha256, string UnicodeAuditSha256, string StateOverlapFileSha256,
    int ExcludedStates, long OverlapRowsRemoved, long EligibleDevelopmentRecords, int ValidationPerSource,
    int OriginalForwards, int RotatedForwards, int AdaptationUpdates, string MomentsSha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SnliDevelopment? Snli { get; init; }
}

internal sealed record SnliDevelopment(PositionMetrics Positions, SemanticSummary Overall,
    SemanticSummary[] ByLabel, int[][] Votes);

internal sealed record BooleanReport(string Status, string RunId, InputIdentity Inputs, long Updates,
    string CursorSha256, string CheckpointSha256, string WeightsSha256, string MomentsSha256, string GpuUuid,
    int ProcessId, DateTime ProcessStartUtc, string TrainerSha256, string EvaluatorSha256,
    string UnicodeAuditSha256, string StateOverlapFileSha256, int BoolQBeforeFiltering, int BoolQOverlapRows,
    BooleanDiagnostics BoolQ, int OriginalForwards, int AdaptationUpdates, bool QualityAccepted, bool Calibrated);

[JsonSerializable(typeof(UnicodeReport))]
[JsonSerializable(typeof(CleanReport))]
[JsonSerializable(typeof(BooleanReport))]
internal partial class CleanJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    private const int PerSource = 32;
    private const string Normalization = "sha256(utf8(upperInvariant(trim(NFKC(state)))))";
    private static string StateKey(string text) =>
        Data.Hash(text.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant());

    private static HashSet<string> LoadKeys(TextReader reader, int expected, RunBudget budget)
    {
        if (expected is < 0 or > 1_619_168) throw new InvalidDataException("State count bound.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < expected; i++)
        {
            budget.Check();
            var line = reader.ReadLine();
            if (line is not { Length: 64 } || !line.All(char.IsAsciiHexDigitLower) || !keys.Add(line))
                throw new InvalidDataException("Invalid, truncated or duplicate state key.");
        }
        if (reader.ReadLine() is not null) throw new InvalidDataException("Unexpected state keys.");
        return keys;
    }

    private static IEnumerable<(TrainingRow, string, bool)> Eligible(
        IEnumerable<(TrainingRow Row, string Source, bool Excluded)> rows, HashSet<string> keys,
        long expected, long remove, RunBudget budget)
    {
        long physical = 0, accepted = 0, dropped = 0;
        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in rows)
        {
            budget.Check();
            if (++physical > MaximumRecords || item.Row.Split != "development")
                throw new InvalidDataException("Expected bounded development inputs.");
            if (item.Excluded) continue;
            if (++accepted > expected) throw new InvalidDataException("Development denominator exceeded.");
            string key = StateKey(item.Row.State);
            if (keys.Contains(key))
            {
                dropped++;
                observed.Add(key);
                continue;
            }
            yield return item;
        }
        if (accepted != expected || dropped != remove || observed.Count != keys.Count)
            throw new InvalidDataException("Development denominator, state coverage or exclusion count mismatch.");
    }

    internal static void CleanDevelopment(string planPath, string planSha, string trainer, string root,
        string cursorSha, string auditPath, string auditSha, string output, RunBudget budget,
        bool booleanOnly = false, string? gpu = null)
    {
        var destination = Path.GetFullPath(output);
        _ = Data.Within(Path.GetDirectoryName(destination)!, Path.GetFileName(destination));
        if (Path.Exists(destination) || destination.StartsWith(Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Fresh destination outside the checkpoint required.");
        string cursorPath = Data.Within(root, "corpus-cursor.json"), cpPath = Data.Within(root, "checkpoint.json");
        string sidecar = auditPath + ".state-overlap.sha256";
        if (Data.FileHash(planPath, budget) != planSha || Data.FileHash(cursorPath, budget) != cursorSha ||
            Data.FileHash(auditPath, budget) != auditSha)
            throw new InvalidDataException("Plan, cursor or audit SHA differs.");
        var plan = Assets.Read(planPath, CorpusWorkflowJson.Default.CorpusRunPlan);
        // In this process Environment.ProcessPath identifies the evaluator. Verify the actual
        // frozen training executable supplied separately, without running it or changing the plan.
        _ = Algorithm(plan);
        if (plan.SchemaVersion is not (3 or 4 or 5) || plan.SequenceEncoding != "json-unicode-v1" ||
            plan.TrainerSha256 is not { Length: 64 } || Data.FileHash(trainer, budget) != plan.TrainerSha256 ||
            !plan.ExperimentalOnly || plan.Epochs != 1 || plan.TrainRecords != 14_592_720 ||
            plan.MaximumTokens != 8192 || plan.MaximumOwnedBytes is < 1048576 or > 25769803776 ||
            plan.Seed != 17 || plan.ExpectedGpuUuid.Length != 32)
            throw new InvalidDataException("Private v3/v4/v5 plan or trainer identity mismatch.");
        var evaluatorSha = Data.FileHash(Environment.ProcessPath!, budget);
        var corpus = new Corpus(plan.CorpusRoot, plan.CorpusManifestSha256, plan.CorpusBindingsSha256, budget);
        var lengths = Lengths(plan, corpus, budget);
        var policy = TrainingPolicy(corpus, lengths, budget);
        var report = Assets.Read(auditPath, CleanJson.Default.UnicodeReport);
        if (report.Status != "PASS_unicode_strict_length_and_supplied_family_only" || !report.CompleteUnicodeScan ||
            report.CorpusManifestSha256 != plan.CorpusManifestSha256 || report.CorpusBindingsSha256 != plan.CorpusBindingsSha256 ||
            report.SourcePolicySha256 != policy.Sha256 || report.LengthReportSha256 != plan.LengthReportSha256 ||
            report.TokenizerSha256 != lengths.TokenizerSha256 || report.SequenceEncoding != plan.SequenceEncoding ||
            report.MaximumTokens != plan.MaximumTokens || report.ShardEofs != corpus.Manifest.Shards.Length ||
            report.Physical != lengths.PhysicalRows || report.Excluded != lengths.ExcludedRows ||
            report.Train != lengths.Train || report.Development != lengths.Development ||
            report.Family.SplitOverlap != 0 || report.OriginalTokenSequence.SplitOverlap != 0 ||
            report.StateKeyMethod != Normalization || report.NormalizedState.AffectedDevelopmentRows < 0 ||
            report.NormalizedState.AffectedDevelopmentRows >= lengths.Development ||
            new FileInfo(sidecar).Length > 110_000_000 || Data.FileHash(sidecar, budget) != report.StateOverlapFileSha256)
            throw new InvalidDataException("Complete Unicode audit or state ledger mismatch.");
        HashSet<string> keys;
        using (var reader = File.OpenText(sidecar))
            keys = LoadKeys(reader, report.NormalizedState.SplitOverlap, budget);
        var cursor = Assets.Read(cursorPath, CorpusWorkflowJson.Default.CorpusCursorReceipt);
        var cp = Assets.Read(cpPath, TrainerJson.Default.CheckpointReceipt);
        var inputs = Identity(plan, planSha, corpus, IndependentModelLoader.ConvertedEncoderSha256, IndependentModelLoader.TokenizerSha256);
        long completed = Resume(root, plan, inputs, budget);
        if (cp.CompletedUpdates != completed || cp.Inputs != inputs || cursor.CompletedUpdates != completed ||
            Data.FileHash(cpPath, budget) != cursor.CheckpointReceiptSha256)
            throw new InvalidDataException("Checkpoint changed during admission.");
        var tokenizerPath = Data.Within(plan.BaseModelRoot, "tokenizer/tokenizer.json");
        if (Data.FileHash(tokenizerPath, budget) != inputs.TokenizerSha256) throw new InvalidDataException("Tokenizer differs.");
        var tokenizer = new TokenizerJson(tokenizerPath, budget.Token);
        long removed = report.NormalizedState.AffectedDevelopmentRows, remaining = lengths.Development - removed;
        Probe[] sample = [];
        TrainingRow[] boolQ = [];
        BooleanDiagnostics? diagnosis = null;
        string fingerprint = "";
        if (booleanOnly)
        {
            boolQ = LoadBoolQ(corpus, keys, budget);
            if (boolQ.Any(row => policy.Failure(row) is not null))
                throw new InvalidDataException("BoolQ development policy differs.");
        }
        else
        {
            sample = SampleDevelopment(Eligible(corpus.Rows(budget, splitFilter: "development"), keys,
                lengths.Development, removed, budget), remaining, PerSource, budget);
            if (sample.Length != 17 * PerSource ||
                lengths.TrainingBySource.Keys.Any(source => sample.Count(item => item.Source == source) != PerSource) ||
                sample.Any(item => keys.Contains(StateKey(item.Row.State)) || policy.Failure(item.Row) is not null))
                throw new InvalidDataException("Expected 32 non-overlapping rows from each of the 17 sources.");
            fingerprint = Data.Hash(corpus.ManifestSha256 + "\n" + string.Join("\n", sample.Select(item => item.Priority)));
            Console.WriteLine($"clean development rows={sample.Length}, removed={removed}, eligible={remaining}, SHA256={fingerprint}");
        }
        var results = new List<Observation>(sample.Length);
        SnliDevelopment? snli = null;
        using var file = new TensorFile(Data.Within(root, "weights.safetensors"), cp.WeightsSha256, budget);
        var weights = Assets.LoadWeights(file, cp.Config, budget, out var head);
        try
        {
            using var device = Device(plan, gpu);
            var baseline = device.GetMemorySnapshot();
            GpuAdmission.RequireMemory(baseline.FreeBytes, plan.MaximumOwnedBytes);
            using (var model = new CudaFullEncoderTrainer(device, cp.Config, weights, head, plan.MaximumOwnedBytes, budget.Token))
            {
                FullEncoderPrediction Predict(TrainingRow row, bool rotate)
                {
                    budget.Check();
                    var input = Workflow.Sequence(tokenizer, row, plan.MaximumTokens, rotate, budget, true);
                    return model.Evaluate(input.Sequence.TokenIds, input.Sequence.MarkerPositions, row.Type, input.Target, budget.Token);
                }
                if (booleanOnly) diagnosis = BooleanDevelopment(boolQ, row => Predict(row, false), budget);
                foreach (var item in sample)
                {
                    var first = Predict(item.Row, false);
                    var rotated = item.Row.Type == MarkerQuestionType.Choice ? Predict(item.Row, true) : null;
                    results.Add(new(item, first, rotated));
                    if (results.Count == 1 || results.Count % 16 == 0)
                        Console.WriteLine($"clean development GPU forward={results.Count}/{sample.Length}");
                }
                if (!booleanOnly && plan.SchemaVersion == 5)
                {
                    var cohort = sample.Where(x => x.Source == SnliSource).Select(x => x.Row).ToArray();
                    if (cohort.Length != PerSource) throw new InvalidDataException("Missing SNLI development rows.");
                    // Record all six orders separately from the original/rotated benchmark.
                    // True and predicted classes are semantic IDs (0,1,2), with column 3 for a tie.
                    int[][] votes = [new int[4], new int[4], new int[4]];
                    var errors = MeasureErrors(cohort, row => Predict(row, false), budget, (row, result) =>
                    {
                        int truth = SnliClass(row.Candidates[UniqueMaximum(row.Target, 3)]);
                        int best = UniqueMaximum(result.Probabilities, 3);
                        votes[truth][best < 0 ? 3 : SnliClass(row.Candidates[best])]++;
                    });
                    if (votes.Sum(x => x.Sum()) != 6 * PerSource ||
                        votes[0][0] + votes[1][1] + votes[2][2] != errors.Overall.Hits)
                        throw new InvalidDataException("Unexpected SNLI vote or hit count.");
                    snli = new(errors.Positions, errors.Overall, errors.ByLabel, votes);
                }
                if (model.CompletedUpdates != 0) throw new InvalidDataException("Unexpected optimizer update.");
            }
            Reclaimed(device, baseline);
        }
        finally { Assets.ClearWeights(weights); Array.Clear(head); }
        if (Data.FileHash(cursorPath, budget) != cursorSha || Data.FileHash(cpPath, budget) != cursor.CheckpointReceiptSha256 ||
            Data.FileHash(planPath, budget) != planSha || Data.FileHash(trainer, budget) != plan.TrainerSha256 ||
            Data.FileHash(auditPath, budget) != auditSha || Data.FileHash(sidecar, budget) != report.StateOverlapFileSha256 ||
            Data.FileHash(tokenizerPath, budget) != inputs.TokenizerSha256)
            throw new InvalidDataException("Snapshot changed during evaluation.");
        using var process = Process.GetCurrentProcess();
        budget.Check();
        if (booleanOnly)
        {
            if (diagnosis is null || diagnosis.Metrics.Rows != boolQ.Length)
                throw new InvalidDataException("Incomplete BoolQ evaluation.");
            Data.WriteNew(output, new BooleanReport("PASS_BoolQ_development_GPU_forward_only", plan.RunId,
                inputs, completed, cursorSha, cursor.CheckpointReceiptSha256, cp.WeightsSha256, cp.MomentsSha256,
                GpuUuid(plan, gpu), process.Id, process.StartTime.ToUniversalTime(), plan.TrainerSha256,
                evaluatorSha, auditSha, report.StateOverlapFileSha256, BoolQRows, BoolQRows - boolQ.Length,
                diagnosis, boolQ.Length + 2 * diagnosis.Pairs.Length, 0, false, false), CleanJson.Default.BooleanReport);
            Console.WriteLine($"Boolean development report SHA256={Data.FileHash(output, budget)}");
            return;
        }
        var sources = results.GroupBy(x => x.Item.Source, StringComparer.Ordinal)
            .Select(g => Summarize(g.Key, null, null, g, budget)).ToArray();
        var slices = results.GroupBy(x => (x.Item.Source, x.Item.Row.Type, x.Item.Row.Language))
            .Select(g => Summarize(g.Key.Source, g.Key.Type.ToString(), g.Key.Language, g, budget)).ToArray();
        budget.Check();
        Data.WriteNew(output, new CleanReport("PASS_state_disjoint_development_GPU_forward_only", plan.RunId,
            inputs, completed, cursorSha, cursor.CheckpointReceiptSha256, cp.WeightsSha256, GpuUuid(plan, gpu),
            process.Id, process.StartTime.ToUniversalTime(), fingerprint, lengths.Development, results.Count,
            sources.Average(s => s.CrossEntropy), sources.Average(s => s.UniformCrossEntropy), sources, slices,
            false, false, plan.TrainerSha256, evaluatorSha, auditSha, report.StateOverlapFileSha256, keys.Count,
            removed, remaining, PerSource, results.Count, sources.Sum(x => x.Rotations), 0, cp.MomentsSha256) { Snli = snli },
            CleanJson.Default.CleanReport);
        Console.WriteLine($"clean development report SHA256={Data.FileHash(output, budget)}");
    }

    internal static void CleanChecks(RunBudget budget)
    {
        string key = StateKey("  Ｔest ");
        if (key != Data.Hash("TEST")) throw new InvalidDataException("State normalization mismatch.");
        var keys = LoadKeys(new StringReader(key), 1, budget);
        var row = new TrainingRow("a", Data.Hash("family"), "id", "development", "en", MarkerQuestionType.Choice,
            "test", "pick", [new("a", "A"), new("b", "B")], [0, 1], Data.Hash("line"), 1);
        (TrainingRow, string, bool)[] data = [(row, "s", false), (row with { RecordId = "b" }, "s", false),
            (row with { RecordId = "c", State = "valid" }, "s", false), (row with { RecordId = "d" }, "s", true)];
        var sample = SampleDevelopment(Eligible(data, keys, 3, 2, budget), 1, 1, budget);
        if (sample.Single().Row.RecordId != "c") throw new InvalidDataException("Wrong selected row.");
        void Reject(Action action)
        {
            budget.Check();
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Invalid input accepted.");
        }
        Reject(() => LoadKeys(new StringReader(key + "\n" + key), 2, budget));
        Reject(() => LoadKeys(new StringReader(key), 2, budget));
        Reject(() => LoadKeys(new StringReader(key), 0, budget));
        Reject(() => Eligible(data, keys, 3, 1, budget).Count());
        Reject(() => Eligible(data, keys, 4, 2, budget).Count());
        Reject(() => Eligible(data, new(keys) { Data.Hash("other") }, 3, 2, budget).Count());
        Reject(() => Eligible([(row with { Split = "train" }, "s", false)], keys, 1, 1, budget).Count());
        Console.WriteLine("PASS synthetic state exclusions, normalization, ledger integrity and split isolation.");
    }
}
