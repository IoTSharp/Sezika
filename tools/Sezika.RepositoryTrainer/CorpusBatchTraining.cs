using System.Diagnostics;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal static partial class CorpusWorkflow
{
    private static int CursorVersion(CorpusRunPlan plan) => plan.SchemaVersion == 5 ? 2 : 1;

    private static long UpdatesPerEpoch(CorpusRunPlan plan) => plan.SchemaVersion == 5
        ? checked((plan.TrainRecords + CorpusBatch.Size - 1) / CorpusBatch.Size)
        : plan.TrainRecords;

    internal static long GlobalUpdates(CorpusRunPlan plan) => checked(UpdatesPerEpoch(plan) * plan.Epochs);

    private static long RecordsAt(CorpusRunPlan plan, long updates)
    {
        if (updates < 0 || updates > GlobalUpdates(plan)) throw new InvalidDataException("Optimizer cursor outside plan.");
        if (plan.SchemaVersion != 5) return updates;
        long width = UpdatesPerEpoch(plan);
        return checked(updates / width * plan.TrainRecords + updates % width * CorpusBatch.Size);
    }

    // The stream position is speculative until the optimizer commits. No stop,
    // retry or save can expose the middle of a batch. Failures discard the stream.
    private static TrainingRow[] ReadBatch(CorpusSchedule stream, CorpusRunPlan plan, long update, RunBudget budget)
    {
        budget.Check();
        long start = RecordsAt(plan, update);
        int count = checked((int)(RecordsAt(plan, update + 1) - start));
        if (stream.Completed != start || count is < 1 or > CorpusBatch.Size)
            throw new InvalidDataException("Invalid start of batch.");
        var rows = new TrainingRow[count];
        for (int i = 0; i < count; i++)
        {
            budget.Check();
            if (!stream.TryRead(out var item) || item.Row.Split != "train" || item.Row.Source?.Dataset != item.Source)
                throw new InvalidDataException("Incomplete or misattributed batch.");
            rows[i] = item.Row;
            stream.CompleteEpoch();
        }
        return rows;
    }

    private sealed record EncodedBatch(FullEncoderExample[] Examples, float[] Weights,
        string[] Sources, Dictionary<string, SourceTiming> Counts, bool Padded);

    private static EncodedBatch EncodeBatch(TrainingRow[] rows, CorpusRunPlan plan, long first,
        CorpusSourcePolicy policy, CorpusLengthReceipt lengths, TokenizerJson tokenizer, int padFirstTo, RunBudget budget)
    {
        if (rows.Length is < 1 or > CorpusBatch.Size) throw new InvalidDataException("Batch size.");
        var counts = new Dictionary<string, SourceTiming>(StringComparer.Ordinal);
        var input = new (TrainingRow Row, float Weight)[rows.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            budget.Check();
            float scale = CheckedRate(rows[i], policy, lengths);
            string source = rows[i].Source!.Dataset;
            var sample = CorpusRecipe.Prepare(plan, rows[i], first + i, true, budget);
            if (sample.Rotate) throw new InvalidDataException("Unexpected extra rotation.");
            input[i] = (sample.Row, sample.LossWeight * scale);
            var previous = counts.GetValueOrDefault(source) ?? new SourceTiming(0, 0, 0, scale);
            counts[source] = previous with { Rows = previous.Rows + 1 };
        }
        var expanded = CorpusBatch.Expand(input, budget);
        var examples = new FullEncoderExample[expanded.Length];
        var weights = new float[expanded.Length];
        var sources = new string[expanded.Length];
        bool padded = false;
        for (int i = 0; i < expanded.Length; i++)
        {
            budget.Check();
            var (row, weight) = expanded[i];
            var encoded = Workflow.Sequence(tokenizer, row, plan.MaximumTokens, false, budget, true);
            var ids = encoded.Sequence.TokenIds;
            if (i == 0 && padFirstTo != 0)
            {
                if (ids.Length != lengths.LongestTrainingTokens || ids.Length > padFirstTo || padFirstTo > plan.MaximumTokens)
                    throw new InvalidDataException("Longest profile shape changed.");
                padded = ids.Length < padFirstTo;
                if (padded) ids = [.. ids, .. Enumerable.Repeat(tokenizer.EosId, padFirstTo - ids.Length)];
            }
            examples[i] = new(ids, encoded.Sequence.MarkerPositions, row.Type, encoded.Target);
            weights[i] = weight;
            sources[i] = row.Source!.Dataset;
        }
        return new(examples, weights, sources, counts, padded);
    }

    private const string OrderedTimingBasis = "estimated_by_batch_token_share_v1";

    // A group returns all its losses after the same blocking copy. Per-source
    // callbacks cannot measure a split of that duration. Allocate batch time by
    // actual expanded token counts and mark the estimate on the stage receipt.
    private static void EstimateSourceTimes(EncodedBatch batch, int tokens, double seconds, RunBudget budget)
    {
        if (tokens < 1 || !double.IsFinite(seconds) || seconds < 0)
            throw new InvalidDataException("Invalid batch duration or token count.");
        for (int i = 0; i < batch.Examples.Length; i++)
        {
            budget.Check();
            string source = batch.Sources[i];
            var count = batch.Counts[source];
            int length = batch.Examples[i].Ids.Length;
            batch.Counts[source] = count with
            {
                Examples = count.Examples + 1,
                Tokens = count.Tokens + length,
                ComputeSeconds = count.ComputeSeconds + seconds * length / tokens
            };
        }
    }

    private static FullEncoderGradientResult BackwardBatch(EncodedBatch batch, CudaFullEncoderTrainer trainer,
        Dictionary<string, SourceTiming>? totals, RunBudget budget, bool ordered = false)
    {
        long before = Stopwatch.GetTimestamp();
        int observed = 0;
        void Observe(int done, int size)
        {
            budget.Check();
            if (size != batch.Examples.Length || done != ++observed) throw new InvalidDataException("Batch progress.");
            string source = batch.Sources[done - 1];
            var count = batch.Counts[source];
            long now = Stopwatch.GetTimestamp();
            batch.Counts[source] = count with
            {
                Examples = count.Examples + 1,
                Tokens = count.Tokens + batch.Examples[done - 1].Ids.Length,
                ComputeSeconds = count.ComputeSeconds + Stopwatch.GetElapsedTime(before, now).TotalSeconds
            };
            before = now;
        }
        var result = trainer.BackwardWeightedBatch(batch.Examples, batch.Weights, 600, budget.Token,
            ordered ? null : Observe);
        if (ordered)
        {
            EstimateSourceTimes(batch, result.TokenCount, Stopwatch.GetElapsedTime(before).TotalSeconds, budget);
            observed = batch.Examples.Length;
        }
        if (observed != batch.Examples.Length || result.TokenCount != batch.Counts.Values.Sum(x => x.Tokens))
            throw new InvalidDataException("Incomplete reverse batch.");
        if (totals != null)
        {
            foreach (var (source, count) in batch.Counts)
            {
                budget.Check();
                var old = totals.GetValueOrDefault(source) ?? new SourceTiming(0, 0, 0, count.RateScale);
                totals[source] = new SourceTiming(old.Rows + count.Rows, old.Tokens + count.Tokens,
                    old.ComputeSeconds + count.ComputeSeconds, count.RateScale) { Examples = old.Examples + count.Examples };
            }
        }
        return result;
    }

    private static void CheckBatchReport(CorpusRunPlan plan, CorpusStageReceipt report)
    {
        var counts = report.StageBySource;
        long end = RecordsAt(plan, report.CompletedUpdates);
        if (report.SourceTimingBasis != (plan.ExecutionMode == OrderedFp32Mode ? OrderedTimingBasis : null) ||
            report.Heads is not { } heads || counts is not { Count: >= 1 and <= 17 } ||
            report.CompletedRecords != end || report.CompletedEpochs != end / plan.TrainRecords ||
            report.WithinEpoch != end % plan.TrainRecords || report.GlobalUpdates != GlobalUpdates(plan) ||
            counts.Values.Sum(x => (long)x.Rows) != end - RecordsAt(plan, report.InitialUpdates) ||
            counts.Values.Sum(x => x.Examples) != report.StageExamples ||
            counts.Values.Sum(x => x.Tokens) != report.StageTokens ||
            counts.Any(kv => kv.Value.Rows <= 0 || !double.IsFinite(kv.Value.ComputeSeconds) || kv.Value.ComputeSeconds < 0 ||
                kv.Value.Examples != kv.Value.Rows * (kv.Key == CorpusBatch.SnliSource ? 6L : 1L) ||
                kv.Value.Tokens < 2 * kv.Value.Examples || kv.Value.Tokens > plan.MaximumTokens * kv.Value.Examples))
            throw new InvalidDataException("Physical, expanded, token or update counts differ.");
        heads.Validate(report.CompletedUpdates);
    }

    private static int BatchScheduleChecks(Corpus corpus, CorpusRunPlan baseline, RunBudget budget)
    {
        budget.Check();
        var plan = baseline with { SchemaVersion = 5, Schedule = BatchSchedule };
        var uneven = plan with { TrainRecords = 9 };
        if (GlobalUpdates(plan) != 2 || RecordsAt(plan, 1) != 6 ||
            GlobalUpdates(uneven) != 4 || RecordsAt(uneven, 1) != 8 || RecordsAt(uneven, 2) != 9 ||
            RecordsAt(uneven, 3) != 17 || RecordsAt(uneven, 4) != 18 ||
            GlobalUpdates(plan with { TrainRecords = 14_592_720, Epochs = 1 }) != 1_824_090 ||
            GlobalUpdates(baseline) != 12) throw new InvalidDataException("Batch shape or epoch math.");
        var counts = new Dictionary<string, long> { ["a"] = 3, ["b"] = 1, ["c"] = 2 };
        using var stream = new CorpusSchedule(corpus, plan, 0, null, budget, counts);
        string[] ReadEpoch(CorpusSchedule schedule)
        {
            var ids = new string[6];
            for (int i = 0; i < ids.Length; i++)
            {
                budget.Check();
                if (!schedule.TryRead(out var item)) throw new InvalidDataException("Early EOF.");
                ids[i] = item.Row.RecordId;
                schedule.CompleteEpoch();
            }
            return ids;
        }
        _ = ReadEpoch(stream);
        var heads = new HeadUpdateCounts(0, 1, 0);
        var cut = stream.Snapshot() with { Heads = heads };
        var second = ReadEpoch(stream);
        using var replay = new CorpusSchedule(corpus, plan, RecordsAt(plan, 1), cut, budget, counts);
        if (!second.SequenceEqual(ReadEpoch(replay)) || replay.TryRead(out _) || stream.TryRead(out _) ||
            cut.Sources?.Length != 0 || cut.Epoch != 1 || cut.Completed != 6)
            throw new InvalidDataException("Tail batch replay differs.");
        var sha = CorpusSchedule.Hash(cut);
        var cp = new CheckpointReceipt(1, plan.RunId, 1, null!, null!, "", "") { Heads = heads, CorpusScheduleSha256 = sha };
        var cursor = new CorpusCursorReceipt(2, plan.RunId, null!, 1, 1, 0, 6, 2, "", Algorithm(plan)) { Schedule = cut };
        CorpusSchedule.RequireBinding(cp, cursor);
        static void Reject(Action test)
        {
            try { test(); } catch (InvalidDataException) { return; }
            throw new InvalidDataException("Bad batch cursor accepted.");
        }
        Reject(() => CorpusSchedule.RequireBinding(cp with { Heads = null }, cursor));
        Reject(() => CorpusSchedule.RequireBinding(cp, cursor with { SchemaVersion = 1 }));
        var changed = cut with { Heads = new HeadUpdateCounts(1, 1, 0) };
        Reject(() => CorpusSchedule.RequireBinding(cp with { Heads = changed.Heads }, cursor with { Schedule = changed }));
        Reject(() => CorpusSchedule.Validate(cut, 1, plan));
        Reject(() => CorpusSchedule.Validate(cut, 6, plan with { SchemaVersion = 4, Schedule = WeightedSchedule }));
        Reject(() => RecordsAt(uneven, 5));
        return 9;
    }
}
