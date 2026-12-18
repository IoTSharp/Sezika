using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record CorpusLaunchReceipt(
    string Status, string RunId, string PlanSha256, string LengthReportSha256,
    string CorpusManifestSha256, string CorpusBindingsSha256, string TokenizerSha256,
    string StateEncoding, string ScheduleAlgorithm, long TrainRecords, int Epochs, long GlobalUpdates,
    int PlannedSources, int CheckedRows, int ObservedSources, Dictionary<string,int> SamplesBySource,
    Dictionary<string,int> SamplesByType, int MinimumTokens, int MaximumTokens, long TotalTokens,
    string ScheduleCursorSha256, bool GpuTrainingRun, bool FullCorpusValidated, bool FormalTrainingAdmitted)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int LogicalBatches { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int ExpandedExamples { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public long PlannedExpandedExamples { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public HeadUpdateCounts? ProjectedHeads { get; init; }
}

[JsonSerializable(typeof(CorpusLaunchReceipt))]
internal partial class CorpusLaunchJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    private static CorpusSourcePolicy TrainingPolicy(Corpus corpus, CorpusLengthReceipt lengths, RunBudget budget)
    {
        if (corpus.Manifest.Pilot || !lengths.CompleteScan || lengths.SourcePolicySha256 is null ||
            lengths.TrainingBySource.Count != 17 || lengths.Train != 14_592_720 ||
            lengths.Development != 1_619_168 || corpus.Manifest.Shards.Length != 353 ||
            lengths.SourcePolicySha256 != "57dfc53a758ad32d7ebcc0cb3b426a80e7da40e6f24be01d1bf7bb13b31655ed")
            throw new InvalidDataException("Expected the complete private 17-source scope.");
        return new CorpusSourcePolicy(Data.Within(corpus.Root, "source-scope-policy.json"), lengths.SourcePolicySha256, budget);
    }

    private static float CheckedRate(TrainingRow row, CorpusSourcePolicy policy, CorpusLengthReceipt lengths)
    {
        if (row.Split!="train" || policy.Failure(row)!=null ||
            !lengths.TrainingBySource.TryGetValue(row.Source!.Dataset, out var count))
            throw new InvalidDataException("Record lies outside the frozen training scope.");
        return RateScale(count);
    }

    // Read only the beginning of the schedule. A simulated input cursor cannot resume an optimizer.
    internal static void LaunchCheck(string planPath, string output, int count, RunBudget budget)
    {
        budget.Check();
        if (count is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(count));
        if (Path.Exists(output)) throw new IOException("Fresh launch check output required.");
        var p = Plan(planPath, budget, out var planSha);
        if (p.SchemaVersion is not (3 or 4 or 5) || p.TrainRecords < count)
            throw new InvalidDataException("Expected a schema 3, 4 or 5 plan and a bounded first-epoch prefix.");
        var corpus = new Corpus(p.CorpusRoot, p.CorpusManifestSha256, p.CorpusBindingsSha256, budget);
        var lengths = Lengths(p, corpus, budget);
        var policy = TrainingPolicy(corpus, lengths, budget);
        if (count >= 17)
        {
            for (int i=0; i<corpus.Manifest.Shards.Length; i++)
            {
                budget.Check();
                corpus.VerifyShard(i,budget);
                if ((i+1)%50==0 || i+1==corpus.Manifest.Shards.Length)
                    Console.WriteLine($"verified shards={i+1}/{corpus.Manifest.Shards.Length}");
            }
        }
        const int sourceCount = 17;
        if (lengths.TrainingBySource.Count != sourceCount)
            throw new InvalidDataException("Expected exactly 17 admitted training sources.");
        var tokenizerPath = Data.Within(p.BaseModelRoot, "tokenizer/tokenizer.json");
        if (Data.FileHash(tokenizerPath, budget) != lengths.TokenizerSha256)
            throw new InvalidDataException("Tokenizer differs from the pinned length report.");
        var tokenizer = new TokenizerJson(tokenizerPath, budget.Token);
        var counts = new Dictionary<string,int>(StringComparer.Ordinal);
        var types = new Dictionary<string,int>(StringComparer.Ordinal);
        long total = 0;
        int shortest = int.MaxValue, longest = 0;
        void Measure(TrainingRow row, bool rotate)
        {
            budget.Check();
            var example = Workflow.Sequence(tokenizer, row, p.MaximumTokens, rotate, budget, true);
            int tokens = example.Sequence.TokenIds.Length;
            if (tokens < 2 || tokens > p.MaximumTokens)
                throw new InvalidDataException("Strict Unicode sequence length differs from the plan.");
            shortest = Math.Min(shortest, tokens);
            longest = Math.Max(longest, tokens);
            total += tokens;
        }
        bool batched = p.SchemaVersion == 5;
        int batches = 0, examples = 0;
        var heads = new HeadUpdateCounts();
        var pending = new (TrainingRow Row, float Weight)[CorpusBatch.Size];
        using var stream = new CorpusSchedule(corpus, p, 0, null, budget, lengths.TrainingBySource);
        for (int step = 0; step < count; step++)
        {
            budget.Check();
            if (!stream.TryRead(out var item) || item.Row.Split != "train" ||
                !lengths.TrainingBySource.TryGetValue(item.Source, out var available))
                throw new InvalidDataException("Early EOF, held-out record or unadmitted source.");
            int seen = counts.GetValueOrDefault(item.Source);
            if ((step < sourceCount && seen != 0) || seen >= available)
                throw new InvalidDataException("Source repeated in the opening cycle or exhausted.");
            var row = item.Row;
            var scale = CheckedRate(row, policy, lengths);
            var sample = CorpusRecipe.Prepare(p, row, step, true, budget);
            if (batched)
            {
                int slot = step % CorpusBatch.Size;
                pending[slot] = (sample.Row, sample.LossWeight * scale);
                if (slot + 1 == CorpusBatch.Size || step + 1 == count)
                {
                    var expanded = CorpusBatch.ExpandSpan(pending.AsSpan(0, slot + 1), budget);
                    foreach (var variant in expanded) Measure(variant.Row, false);
                    examples += expanded.Length;
                    batches++;
                    heads = new HeadUpdateCounts(
                        heads.Choice + (expanded.Any(x => x.Row.Type == MarkerQuestionType.Choice) ? 1 : 0),
                        heads.Boolean + (expanded.Any(x => x.Row.Type == MarkerQuestionType.Boolean) ? 1 : 0),
                        heads.Score + (expanded.Any(x => x.Row.Type == MarkerQuestionType.Score) ? 1 : 0));
                }
            }
            else Measure(sample.Row, sample.Rotate);
            counts[item.Source] = seen + 1;
            var type = row.Type.ToString();
            types[type] = types.GetValueOrDefault(type) + 1;
            stream.CompleteEpoch();
            if (step == 0 || step + 1 == sourceCount || (step + 1) % 128 == 0 || step + 1 == count)
                Console.WriteLine($"launch input rows={step + 1}/{count},sources={counts.Count}/{sourceCount},tokens={total}");
        }
        if (counts.Count != Math.Min(count, sourceCount) || stream.Completed != count ||
            counts.Values.Sum() != count || types.Values.Sum() != count)
            throw new InvalidDataException("Incomplete launch sample or source coverage.");
        var cursor = stream.Snapshot();
        long plannedExamples = 0;
        if (batched)
        {
            if (!lengths.TrainingBySource.TryGetValue(CorpusBatch.SnliSource, out long snli) ||
                examples != count + 5 * counts.GetValueOrDefault(CorpusBatch.SnliSource) ||
                batches != (count + CorpusBatch.Size - 1) / CorpusBatch.Size)
                throw new InvalidDataException("Unexpected v5 prefix expansion or source denominator.");
            plannedExamples = checked((p.TrainRecords + 5 * snli) * p.Epochs);
            heads.Validate(batches);
            // A prefix ending part-way through an update cannot predict its final head clocks.
            if (count % CorpusBatch.Size == 0 || count == p.TrainRecords)
                cursor = cursor with { Heads = heads };
            Console.WriteLine($"launch batches={batches},expanded={examples},planned_expanded={plannedExamples}");
        }
        CorpusSchedule.Validate(cursor, count, p);
        if (Data.FileHash(planPath, budget) != planSha || Data.FileHash(p.LengthReportPath, budget) != p.LengthReportSha256 ||
            Data.FileHash(tokenizerPath, budget) != lengths.TokenizerSha256)
            throw new InvalidDataException("Launch inputs changed while sampling.");
        var report = new CorpusLaunchReceipt("PASS_corpus_launch_input_prefix_only", p.RunId, planSha,
            p.LengthReportSha256, p.CorpusManifestSha256, p.CorpusBindingsSha256, lengths.TokenizerSha256,
            "json-unicode-v1", Algorithm(p), p.TrainRecords, p.Epochs, GlobalUpdates(p),
            sourceCount, count, counts.Count, counts, types, shortest, longest, total, CorpusSchedule.Hash(cursor),
            false, false, false)
        {
            LogicalBatches = batches, ExpandedExamples = examples, PlannedExpandedExamples = plannedExamples,
            ProjectedHeads = cursor.Heads
        };
        budget.Check();
        Data.WriteNew(output, report, CorpusLaunchJson.Default.CorpusLaunchReceipt);
        Console.WriteLine($"launch prefix SHA256={Data.FileHash(output, budget)}, GPU training=NOT_RUN");
    }
}
