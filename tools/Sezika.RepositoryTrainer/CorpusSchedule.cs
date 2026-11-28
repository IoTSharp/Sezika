using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sezika.RepositoryTrainer;

internal sealed record CorpusSchedulePosition(string Source, int Shard, long Row, long Accepted);

internal sealed record CorpusScheduleCursor(
    int SchemaVersion,
    string Algorithm,
    long Completed,
    long TrainingRecordsPerEpoch,
    int PlannedEpochs,
    long Epoch,
    long WithinEpoch)
{
    // Omit new fields for schema 1 to preserve the original checkpoint digest.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? NextSource { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CorpusSchedulePosition[]? Sources { get; init; }
}

internal sealed class CorpusSchedule : IDisposable
{
    private readonly Corpus corpus;
    private readonly CorpusRunPlan plan;
    private readonly RunBudget budget;
    private readonly long global;
    private readonly Dictionary<string, int[]> shardsBySource;
    private SourceReader[] sources = [];
    private int nextSource;
    private long completed;
    private bool current;
    private bool disposed;

    internal CorpusSchedule(Corpus corpus, CorpusRunPlan plan, long completed, CorpusScheduleCursor? saved, RunBudget budget)
    {
        global = checked(plan.TrainRecords * plan.Epochs);
        if (completed < 0 || completed >= global)
            throw new InvalidDataException("Schedule cursor is outside the unfinished global plan.");
        if (saved is not null)
            Validate(saved, completed, plan);

        this.corpus = corpus;
        this.plan = plan;
        this.budget = budget;
        shardsBySource = corpus.Manifest.Shards
            .Select((shard, index) => (shard, index))
            .Where(item => item.shard.Split == "train")
            .GroupBy(item => item.shard.Source, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(item => item.index).ToArray(), StringComparer.Ordinal);
        if (shardsBySource.Count is < 1 or > 128 || shardsBySource.Keys.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Explicit training source item bound 128.");

        this.completed = completed - completed % plan.TrainRecords;
        try
        {
            if (completed == this.completed)
                return;

            if (saved is { SchemaVersion: 2 })
            {
                StartEpoch(saved.Sources);
                nextSource = saved.NextSource!.Value;
                this.completed = completed;
                return;
            }

            // Schema 1 persisted only the global count. Replay its prefix once
            // to derive physical offsets from the pinned deterministic order.
            for (var step = this.completed; step < completed; step++)
            {
                if (!TryRead(out _))
                    throw new InvalidDataException("Legacy checkpoint extends beyond the schedule.");
                CompleteEpoch();
                if (this.completed % 100_000 == 0)
                    Console.WriteLine($"resume scan={this.completed}/{completed},epoch={this.completed / plan.TrainRecords}");
            }
        }
        catch
        {
            DisposeSources();
            throw;
        }
    }

    internal long Completed => completed;

    internal bool TryRead(out (TrainingRow Row, string Source) item)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        budget.Check();
        if (current)
            throw new InvalidOperationException("The current schedule row must be completed before reading another row.");
        if (completed == global)
        {
            item = default;
            return false;
        }
        if (sources.Length == 0)
            StartEpoch();

        if (!ReadNext(out item))
            throw new InvalidDataException("Complete epoch did not cover every admitted training row.");

        // Look past the final update before exposing it to the trainer. Every
        // source must reach EOF and no extra admissible row may be present.
        if (completed % plan.TrainRecords == plan.TrainRecords - 1 && ReadNext(out _))
            throw new InvalidDataException("Epoch training denominator differs.");
        current = true;
        return true;
    }

    internal void CompleteEpoch()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        budget.Check();
        if (!current)
            throw new InvalidOperationException("A schedule row is required before marking an update complete.");
        completed = checked(completed + 1);
        current = false;
        if (completed % plan.TrainRecords == 0)
            DisposeSources();
    }

    internal CorpusScheduleCursor Snapshot()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (current)
            throw new InvalidOperationException("Cannot snapshot a schedule with an uncommitted row.");
        return new(2, CorpusWorkflow.ScheduleAlgorithm, completed, plan.TrainRecords,
            plan.Epochs, completed / plan.TrainRecords, completed % plan.TrainRecords)
        {
            NextSource = nextSource,
            Sources = sources.Select(source => source.Snapshot()).ToArray()
        };
    }

    internal static string Hash(CorpusScheduleCursor cursor)
    {
        ValidateShape(cursor);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(cursor, CorpusWorkflowJson.Default.CorpusScheduleCursor);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    internal static void RequireBinding(CheckpointReceipt checkpoint, CorpusCursorReceipt cursor)
    {
        var checkpointSha = checkpoint.CorpusScheduleSha256;
        var schedule = cursor.Schedule;
        if (checkpointSha is null && schedule is null)
            return;
        if (checkpointSha is null || schedule is null || checkpointSha != Hash(schedule))
            throw new InvalidDataException("Checkpoint and corpus schedule cursor binding differs.");
    }

    internal static void Validate(CorpusScheduleCursor cursor, long completed, CorpusRunPlan plan)
    {
        ValidateShape(cursor);
        if (cursor.Algorithm != CorpusWorkflow.ScheduleAlgorithm || cursor.Completed != completed ||
            cursor.TrainingRecordsPerEpoch != plan.TrainRecords || cursor.PlannedEpochs != plan.Epochs ||
            cursor.Epoch != completed / plan.TrainRecords || cursor.WithinEpoch != completed % plan.TrainRecords)
            throw new InvalidDataException("Corpus schedule cursor does not match the immutable plan.");
    }

    private static void ValidateShape(CorpusScheduleCursor cursor)
    {
        if (cursor.SchemaVersion is not (1 or 2) || string.IsNullOrWhiteSpace(cursor.Algorithm) ||
            cursor.Completed < 0 || cursor.TrainingRecordsPerEpoch < 1 || cursor.PlannedEpochs < 1 ||
            cursor.Epoch < 0 || cursor.WithinEpoch < 0 || cursor.WithinEpoch >= cursor.TrainingRecordsPerEpoch)
            throw new InvalidDataException("Corpus schedule cursor shape differs.");
        if (cursor.SchemaVersion == 1)
        {
            if (cursor.NextSource is not null || cursor.Sources is not null)
                throw new InvalidDataException("Legacy cursor has unexpected physical positions.");
            return;
        }

        var positions = cursor.Sources ?? throw new InvalidDataException("Source positions missing.");
        if (cursor.NextSource is not int next || positions.Length > 128 ||
            (cursor.WithinEpoch == 0 ? positions.Length != 0 || next != 0 : next < 0 || next >= positions.Length))
            throw new InvalidDataException("Round-robin cursor position differs.");
        var accepted = 0L;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var position in positions)
        {
            if (position is null || string.IsNullOrWhiteSpace(position.Source) || !names.Add(position.Source) ||
                position.Shard is < 0 or > 4096 || position.Row is < 0 or > 50_000 ||
                position.Accepted < 0 || position.Accepted > cursor.WithinEpoch - accepted)
                throw new InvalidDataException("Physical source cursor differs.");
            accepted += position.Accepted;
        }
        if (accepted != cursor.WithinEpoch)
            throw new InvalidDataException("Source and global accepted denominators differ.");
    }

    private void StartEpoch(CorpusSchedulePosition[]? saved = null)
    {
        var prefix = plan.Seed.ToString(CultureInfo.InvariantCulture) + "\n" +
            (completed / plan.TrainRecords).ToString(CultureInfo.InvariantCulture) + "\n";
        var order = shardsBySource.Keys.OrderBy(source => Data.Hash(prefix + source), StringComparer.Ordinal).ToArray();
        if (saved is not null && saved.Length != order.Length)
            throw new InvalidDataException("Committed source set differs from the manifest.");

        var readers = new List<SourceReader>(order.Length);
        for (var index = 0; index < order.Length; index++)
        {
            budget.Check();
            var source = order[index];
            readers.Add(new SourceReader(corpus, budget, source, shardsBySource[source], saved?[index]));
        }
        sources = readers.ToArray();
    }

    private bool ReadNext(out (TrainingRow Row, string Source) item)
    {
        for (var checkedSources = 0; checkedSources < sources.Length; checkedSources++)
        {
            budget.Check();
            var source = sources[nextSource];
            nextSource = (nextSource + 1) % sources.Length;
            if (source.TryRead(out item))
                return true;
        }
        item = default;
        return false;
    }

    private void DisposeSources()
    {
        foreach (var source in sources)
            source.Dispose();
        sources = [];
        nextSource = 0;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        DisposeSources();
    }

    private sealed class SourceReader : IDisposable
    {
        private readonly Corpus corpus;
        private readonly RunBudget budget;
        private readonly string source;
        private readonly int[] shards;
        private IEnumerator<(TrainingRow Row, string Source, bool Excluded)>? rows;
        private int shard;
        private long row;
        private long accepted;

        internal SourceReader(Corpus corpus, RunBudget budget, string source, int[] shards, CorpusSchedulePosition? saved)
        {
            this.corpus = corpus;
            this.budget = budget;
            this.source = source;
            this.shards = shards;
            if (saved is null)
                return;
            if (saved.Source != source || saved.Shard > shards.Length ||
                (saved.Shard == shards.Length ? saved.Row != 0 : saved.Row > corpus.Manifest.Shards[shards[saved.Shard]].Records))
                throw new InvalidDataException("Physical source cursor does not match the manifest.");
            shard = saved.Shard;
            row = saved.Row;
            accepted = saved.Accepted;
            var physical = row;
            for (var index = 0; index < shard; index++)
            {
                budget.Check();
                // Check skipped immutable bytes without reopening and parsing
                // every committed record from preceding shards.
                corpus.VerifyShard(shards[index], budget);
                physical += corpus.Manifest.Shards[shards[index]].Records;
            }
            if (accepted > physical)
                throw new InvalidDataException("Accepted source count is outside its physical prefix.");
        }

        internal CorpusSchedulePosition Snapshot() => new(source, shard, row, accepted);

        internal bool TryRead(out (TrainingRow Row, string Source) item)
        {
            for (; shard < shards.Length; shard++, row = 0)
            {
                budget.Check();
                var manifestIndex = shards[shard];
                rows ??= corpus.RowsForShard(manifestIndex, budget, row).GetEnumerator();
                var records = corpus.Manifest.Shards[manifestIndex].Records;
                for (; row < records;)
                {
                    budget.Check();
                    if (!rows.MoveNext())
                        throw new InvalidDataException("Source ended inside its declared shard.");
                    row++;
                    var entry = rows.Current;
                    if (entry.Excluded)
                        continue;
                    accepted++;
                    item = (entry.Row, source);
                    return true;
                }
                if (rows.MoveNext())
                    throw new InvalidDataException("Source continued past its declared shard.");
                Dispose();
            }
            item = default;
            return false;
        }

        public void Dispose()
        {
            rows?.Dispose();
            rows = null;
        }
    }
}

internal static partial class CorpusWorkflow
{
    private static int OptimizationScheduleChecks(Corpus corpus, CorpusRunPlan plan, string[] expected, RunBudget budget)
    {
        var checks = 0;
        for (var cursor = 0; cursor < expected.Length; cursor++)
        {
            budget.Check();
            CorpusScheduleCursor snapshot;
            using (var baseline = new CorpusSchedule(corpus, plan, 0, null, budget))
            {
                for (var step = 0; step < cursor; step++)
                {
                    if (!baseline.TryRead(out var item) || item.Row.RecordId != expected[step])
                        throw new InvalidDataException("Physical cursor prefix differs.");
                    baseline.CompleteEpoch();
                }
                snapshot = baseline.Snapshot();
            }

            var legacy = new CorpusScheduleCursor(1, ScheduleAlgorithm, cursor, plan.TrainRecords,
                plan.Epochs, cursor / plan.TrainRecords, cursor % plan.TrainRecords);
            foreach (var saved in new[] { snapshot, legacy })
            {
                using var schedule = new CorpusSchedule(corpus, plan, cursor, saved, budget);
                for (var step = cursor; step < expected.Length; step++)
                {
                    if (!schedule.TryRead(out var item) || item.Row.RecordId != expected[step])
                        throw new InvalidDataException("Physical or legacy schedule changed the update order.");
                    schedule.CompleteEpoch();
                }
                var final = schedule.Snapshot();
                if (schedule.TryRead(out _) || final is not { SchemaVersion: 2, NextSource: 0, Sources.Length: 0 } ||
                    final.Completed != expected.Length || final.Epoch != plan.Epochs || final.WithinEpoch != 0)
                    throw new InvalidDataException("Schedule completion cursor differs.");
                checks++;
            }

            if (snapshot.Sources is { Length: > 0 })
            {
                var invalid = snapshot.Sources.ToArray();
                // A foreign source with the same checkpoint position must fail.
                invalid[0] = invalid[0] with { Source = "not-in-manifest" };
                var rejected = false;
                try
                {
                    using var schedule = new CorpusSchedule(corpus, plan, cursor, snapshot with { Sources = invalid }, budget);
                }
                catch (InvalidDataException)
                {
                    rejected = true;
                }
                if (!rejected)
                    throw new InvalidDataException("Foreign training source cursor was accepted.");
                checks++;
            }
        }
        return checks;
    }
}
