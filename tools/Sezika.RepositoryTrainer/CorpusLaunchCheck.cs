using System.Text.Json.Serialization;
using Sezika;

namespace Sezika.RepositoryTrainer;

internal sealed record CorpusLaunchReceipt(
    string Status, string RunId, string PlanSha256, string LengthReportSha256,
    string CorpusManifestSha256, string CorpusBindingsSha256, string TokenizerSha256,
    string StateEncoding, string ScheduleAlgorithm, long TrainRecords, int Epochs, long GlobalUpdates,
    int PlannedSources, int CheckedRows, int ObservedSources, Dictionary<string,int> SamplesBySource,
    Dictionary<string,int> SamplesByType, int MinimumTokens, int MaximumTokens, long TotalTokens,
    string ScheduleCursorSha256, bool GpuTrainingRun, bool FullCorpusValidated, bool FormalTrainingAdmitted);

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
        if (p.SchemaVersion is not (3 or 4) || p.TrainRecords < count)
            throw new InvalidDataException("Expected a schema 3 or 4 plan and a bounded first-epoch prefix.");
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
            _ = CheckedRate(row,policy,lengths);
            var sample = CorpusRecipe.Prepare(p, row, step, true, budget);
            var example = Workflow.Sequence(tokenizer, sample.Row, p.MaximumTokens, sample.Rotate, budget, true);
            int tokens = example.Sequence.TokenIds.Length;
            if (tokens < 2 || tokens > p.MaximumTokens)
                throw new InvalidDataException("Strict Unicode sequence length differs from the plan.");
            shortest = Math.Min(shortest, tokens);
            longest = Math.Max(longest, tokens);
            total += tokens;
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
        CorpusSchedule.Validate(cursor, count, p);
        if (Data.FileHash(planPath, budget) != planSha || Data.FileHash(p.LengthReportPath, budget) != p.LengthReportSha256 ||
            Data.FileHash(tokenizerPath, budget) != lengths.TokenizerSha256)
            throw new InvalidDataException("Launch inputs changed while sampling.");
        var report = new CorpusLaunchReceipt("PASS_corpus_launch_input_prefix_only", p.RunId, planSha,
            p.LengthReportSha256, p.CorpusManifestSha256, p.CorpusBindingsSha256, lengths.TokenizerSha256,
            "json-unicode-v1", Algorithm(p), p.TrainRecords, p.Epochs, checked(p.TrainRecords * p.Epochs),
            sourceCount, count, counts.Count, counts, types, shortest, longest, total, CorpusSchedule.Hash(cursor),
            false, false, false);
        budget.Check();
        Data.WriteNew(output, report, CorpusLaunchJson.Default.CorpusLaunchReceipt);
        Console.WriteLine($"launch prefix SHA256={Data.FileHash(output, budget)}, GPU training=NOT_RUN");
    }
}
