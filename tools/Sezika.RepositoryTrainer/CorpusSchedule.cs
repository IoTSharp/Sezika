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

    // Included in the schedule digest only for committed v5 optimizer boundaries.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Sezika.Cuda.HeadUpdateCounts? Heads { get; init; }
}

internal sealed class CorpusSchedule : IDisposable
{
    private readonly Corpus corpus;
    private readonly CorpusRunPlan plan;
    private readonly RunBudget budget;
    private readonly long global;
    private readonly Dictionary<string, int[]> shardsBySource;
    private readonly Dictionary<string, long>? trainingBySource;
    private ProportionalOrder? proportional;
    private SourceReader[] sources = [];
    private int nextSource;
    private long completed;
    private bool current;
    private bool disposed;

    internal CorpusSchedule(Corpus corpus, CorpusRunPlan plan, long completed, CorpusScheduleCursor? saved, RunBudget budget,
        IReadOnlyDictionary<string, long>? counts = null)
    {
        _ = CorpusWorkflow.Algorithm(plan);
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
        if (plan.Schedule is CorpusWorkflow.ProportionalSchedule or CorpusWorkflow.BalancedSchedule or CorpusWorkflow.WeightedSchedule or CorpusWorkflow.BatchSchedule)
        {
            if (completed != 0 && saved is null)
                throw new InvalidDataException("Proportional resume requires a bound physical cursor.");
            if (counts is null || counts.Count is < 1 or > 128 || plan.TrainRecords is < 1 or > 50_000_000)
                throw new InvalidDataException("Proportional order requires complete bounded length counts.");
            trainingBySource = new(StringComparer.Ordinal);
            long total = 0;
            foreach (var (source, count) in counts)
            {
                budget.Check();
                if (count < 1 || count > plan.TrainRecords - total || !shardsBySource.TryGetValue(source, out var shards) ||
                    count > shards.Sum(index => (long)corpus.Manifest.Shards[index].Records))
                    throw new InvalidDataException("Length count does not fit the source or epoch.");
                trainingBySource.Add(source, count);
                total += count;
            }
            if (total != plan.TrainRecords)
                throw new InvalidDataException("Proportional source counts differ from the epoch total.");
        }

        this.completed = completed - completed % plan.TrainRecords;
        try
        {
            if (completed == this.completed)
                return;

            if (saved is { SchemaVersion: 2 or 3 })
            {
                StartEpoch(saved.Sources);
                nextSource = saved.NextSource ?? 0;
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
        return new(trainingBySource is null ? 2 : 3, CorpusWorkflow.Algorithm(plan), completed, plan.TrainRecords,
            plan.Epochs, completed / plan.TrainRecords, completed % plan.TrainRecords)
        {
            NextSource = trainingBySource is null ? nextSource : null,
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
        if (checkpoint.Heads != schedule?.Heads || (cursor.SchemaVersion == 2) != checkpoint.Heads.HasValue)
            throw new InvalidDataException("Missing or mismatched active head clocks.");
        checkpoint.Heads?.Validate(checkpoint.CompletedUpdates);
        if (checkpointSha is null && schedule is null && cursor.ScheduleAlgorithm == CorpusWorkflow.ScheduleAlgorithm)
            return;
        if (checkpointSha is null || schedule is null || schedule.Algorithm != cursor.ScheduleAlgorithm || checkpointSha != Hash(schedule))
            throw new InvalidDataException("Checkpoint and corpus schedule cursor binding differs.");
    }

    internal static void Validate(CorpusScheduleCursor cursor, long completed, CorpusRunPlan plan)
    {
        ValidateShape(cursor);
        if (cursor.Algorithm != CorpusWorkflow.Algorithm(plan) ||
            (cursor.SchemaVersion == 3) != (plan.Schedule is CorpusWorkflow.ProportionalSchedule or CorpusWorkflow.BalancedSchedule or CorpusWorkflow.WeightedSchedule or CorpusWorkflow.BatchSchedule) ||
            cursor.Completed != completed ||
            cursor.TrainingRecordsPerEpoch != plan.TrainRecords || cursor.PlannedEpochs != plan.Epochs ||
            cursor.Epoch != completed / plan.TrainRecords || cursor.WithinEpoch != completed % plan.TrainRecords)
            throw new InvalidDataException("Corpus schedule cursor does not match the immutable plan.");
    }

    private static void ValidateShape(CorpusScheduleCursor cursor)
    {
        if (cursor.SchemaVersion is not (1 or 2 or 3) || string.IsNullOrWhiteSpace(cursor.Algorithm) ||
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
        if (positions.Length > 128 || (cursor.WithinEpoch == 0) != (positions.Length == 0))
            throw new InvalidDataException("Physical cursor position count differs.");
        if (cursor.SchemaVersion == 3 ? cursor.NextSource is not null :
            cursor.NextSource is not int next || (positions.Length == 0 ? next != 0 : next < 0 || next >= positions.Length))
            throw new InvalidDataException("Unexpected schedule selector in cursor.");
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
        if (trainingBySource is not null)
        {
            // Fully excluded sources can still have physical train shards and no length count.
            // Read their exclusion ledgers through EOF rather than silently dropping the source.
            var totals = order.Select(source => trainingBySource.GetValueOrDefault(source)).ToArray();
            var seen = saved?.Select(position => position.Accepted).ToArray() ?? new long[order.Length];
            proportional = new ProportionalOrder(totals, seen, budget, plan.Schedule is CorpusWorkflow.BalancedSchedule or CorpusWorkflow.WeightedSchedule or CorpusWorkflow.BatchSchedule);
            for (var index = 0; index < order.Length; index++)
            {
                budget.Check();
                if (seen[index] == totals[index] && sources[index].TryRead(out _))
                    throw new InvalidDataException("Unexpected training row after the admitted source count.");
            }
        }
    }

    private bool ReadNext(out (TrainingRow Row, string Source) item)
    {
        if (proportional is not null)
        {
            if (!proportional.TryTake(out var index, out var last))
            {
                item = default;
                return false;
            }
            var reader = sources[index];
            // Check the trailing excluded rows and EOF before returning each source's last update.
            if (!reader.TryRead(out item) || (last && reader.TryRead(out _)))
                throw new InvalidDataException("Source EOF differs from the pinned proportional count.");
            return true;
        }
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
        proportional = null;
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

// Merge each source's evenly spaced record midpoints. Equal priorities retain the
// epoch's seeded source order. No floating point, oversampling or state per record.
internal sealed class ProportionalOrder
{
    private readonly long[] totals;
    private readonly long[] accepted;
    private readonly RunBudget budget;

    private readonly bool firstPass;

    internal ProportionalOrder(long[] totals, long[] accepted, RunBudget budget, bool firstPass = false)
    {
        if (totals.Length is < 1 or > 128 || accepted.Length != totals.Length)
            throw new InvalidDataException("Proportional selector source count differs.");
        this.totals = totals;
        this.accepted = accepted;
        this.budget = budget;
        this.firstPass = firstPass;
        int last = -1, next = -1;
        for (var i = 0; i < totals.Length; i++)
        {
            budget.Check();
            if (totals[i] is < 0 or > 50_000_000 || accepted[i] < 0 || accepted[i] > totals[i])
                throw new InvalidDataException("Proportional cursor exceeds its source total.");
            if (accepted[i] > 0 && (last < 0 || Earlier(last, accepted[last] - 1, i, accepted[i] - 1)))
                last = i;
            if (accepted[i] < totals[i] && (next < 0 || Earlier(i, accepted[i], next, accepted[next])))
                next = i;
        }
        // The same ordering validates the cut between consumed and unread rows,
        // including a cut inside the seeded first pass or a tie between midpoints.
        if (last >= 0 && next >= 0 && Earlier(next, accepted[next], last, accepted[last] - 1))
            throw new InvalidDataException("Cursor is not a prefix of the proportional order.");
    }

    private bool Earlier(int left, long a, int right, long b)
    {
        // Every nonempty source's first row precedes all remaining rows in v3.
        // Compare zero-based ordinals over the remaining counts after that pass.
        // No midpoint is ever computed for a singleton or empty source in v3.
        if (firstPass && (a == 0 || b == 0))
            return a == 0 && (b != 0 || left < right);
        var offset = firstPass ? 1L : 0L;
        var x = checked((2 * (a - offset) + 1) * (totals[right] - offset));
        var y = checked((2 * (b - offset) + 1) * (totals[left] - offset));
        return x < y || (x == y && left < right);
    }

    internal bool TryTake(out int index, out bool last)
    {
        budget.Check();
        index = -1;
        for (var i = 0; i < totals.Length; i++)
            if (accepted[i] < totals[i] && (index < 0 || Earlier(i, accepted[i], index, accepted[index])))
                index = i;
        last = index >= 0 && ++accepted[index] == totals[index];
        return index >= 0;
    }
}

internal static partial class CorpusWorkflow
{
    private static int ProportionalChecks(Corpus corpus, CorpusRunPlan baseline, RunBudget budget)
    {
        var checks = 0;
        void Reject(Action action)
        {
            budget.Check();
            try { action(); }
            catch (InvalidDataException) { checks++; return; }
            throw new InvalidDataException("A malformed proportional plan or cursor was accepted.");
        }

        var plan = baseline with { SchemaVersion = 2, Schedule = ProportionalSchedule };
        var counts = new Dictionary<string, long>(StringComparer.Ordinal) { ["a"] = 3, ["b"] = 1, ["c"] = 2 };
        string Order(CorpusRunPlan p) => Identity(p, Data.Hash("fixture"), corpus, new('4', 64), new('5', 64)).OrderSha256;
        if (Order(plan) == Order(baseline) || Order(plan) == Order(plan with { LengthReportSha256 = new('6', 64) }))
            throw new InvalidDataException("Schedule or count identity missing from proportional order.");
        checks++;
        Reject(() => Algorithm(baseline with { Schedule = ProportionalSchedule }));
        Reject(() => Algorithm(plan with { Schedule = null }));
        Reject(() => Algorithm(plan with { Schedule = "unknown" }));
        Reject(() => { using var s = new CorpusSchedule(corpus, plan, 0, null, budget); });
        Reject(() => { using var s = new CorpusSchedule(corpus, plan, 1, null, budget, counts); });
        Reject(() => { using var s = new CorpusSchedule(corpus, plan, 0, null, budget, new Dictionary<string,long>(counts) { ["a"] = 2 }); });
        Reject(() => { using var s = new CorpusSchedule(corpus, plan, 0, null, budget, new Dictionary<string,long>(counts) { ["b"] = 0, ["x"] = 1 }); });
        Reject(() => new ProportionalOrder([3, 1], [0, 1], budget));
        Reject(() => new ProportionalOrder([1, 1], [0, 1], budget));
        Reject(() => new ProportionalOrder([1, 2], [2, 0], budget));

        // One example out of 1,001 belongs in the middle, not at the start.
        var skew = new ProportionalOrder([1000, 1, 0], [0, 0, 0], budget);
        for (var step = 0; step < 1001; step++)
        {
            if (!skew.TryTake(out var source, out var last) || source != (step == 500 ? 1 : 0) ||
                last != (step is 500 or 1000))
                throw new InvalidDataException("Proportional midpoint or exhaustion differs.");
        }
        if (skew.TryTake(out _, out _)) throw new InvalidDataException("Proportional source was oversampled.");
        checks++;

        // 'a' has a trailing excluded row. Both altered totals sum to six and fit
        // the physical shards but one source must still fail its admitted EOF.
        Reject(() =>
        {
            using var s = new CorpusSchedule(corpus, plan, 0, null, budget,
                new Dictionary<string,long>(counts) { ["a"] = 4, ["c"] = 1 });
            for (var i = 0; i < 6 && s.TryRead(out _); i++) s.CompleteEpoch();
        });
        Reject(() =>
        {
            using var s = new CorpusSchedule(corpus, plan, 0, null, budget,
                new Dictionary<string,long> { ["a"] = 4, ["c"] = 2 });
            s.TryRead(out _);
        });

        var snapshots = new CorpusScheduleCursor[12];
        var expected = new string[12];
        using (var s = new CorpusSchedule(corpus, plan, 0, null, budget, counts))
        {
            for (var i = 0; i < snapshots.Length; i++)
            {
                budget.Check();
                var saved = s.Snapshot();
                var raw = JsonSerializer.SerializeToUtf8Bytes(saved, CorpusWorkflowJson.Default.CorpusScheduleCursor);
                snapshots[i] = JsonSerializer.Deserialize(raw, CorpusWorkflowJson.Default.CorpusScheduleCursor)!;
                if (saved.SchemaVersion != 3 || saved.NextSource is not null ||
                    CorpusSchedule.Hash(snapshots[i]) != CorpusSchedule.Hash(saved) || !s.TryRead(out var row))
                    throw new InvalidDataException("Proportional roundtrip or record count differs.");
                expected[i] = row.Row.RecordId;
                s.CompleteEpoch();
            }
            if (s.TryRead(out _) || s.Snapshot() is not { Epoch: 2, Sources.Length: 0, WithinEpoch: 0 })
                throw new InvalidDataException("Proportional schedule did not terminate at EOF.");
        }
        for (var e = 0; e < 2; e++)
        {
            budget.Check();
            var rows = expected.AsSpan(e * 6, 6);
            if (rows[0] != "a1" || rows[1] != "c1" || rows[4] != "c2" || rows[5] != "a3" ||
                !((rows[2] == "a2" && rows[3] == "b1") || (rows[2] == "b1" && rows[3] == "a2")))
                throw new InvalidDataException("Per-source order, exclusion or midpoint coverage differs.");
            checks++;
        }
        for (var i = 0; i < expected.Length; i++)
        {
            budget.Check();
            using var s = new CorpusSchedule(corpus, plan, i, snapshots[i], budget, counts);
            for (var j = i; j < expected.Length; j++)
            {
                if (!s.TryRead(out var item) || item.Row.RecordId != expected[j])
                    throw new InvalidDataException("Proportional order changed over a checkpoint boundary.");
                s.CompleteEpoch();
            }
            checks++;
        }
        Reject(() => CorpusSchedule.Validate(snapshots[1], 1, baseline));
        Reject(() => CorpusSchedule.Validate(snapshots[1] with { Algorithm = ScheduleAlgorithm }, 1, plan));
        Reject(() => CorpusSchedule.Validate(snapshots[1] with { SchemaVersion = 2, NextSource = 0 }, 1, plan));
        Reject(() => CorpusSchedule.Validate(snapshots[1] with { SchemaVersion = 1, Sources = null }, 1, plan));
        Reject(() => CorpusSchedule.Validate(snapshots[1] with { NextSource = 0 }, 1, plan));
        Console.WriteLine($"proportional schedule checks={checks},fixture only");
        return checks + BalancedChecks(corpus, baseline, counts, snapshots[1], budget);
    }

    private static int BalancedChecks(Corpus corpus, CorpusRunPlan baseline, Dictionary<string,long> counts,
        CorpusScheduleCursor v2, RunBudget budget)
    {
        var plan = baseline with { SchemaVersion = 3, Schedule = BalancedSchedule };
        var checks = 0;
        void Reject(Action action)
        {
            budget.Check();
            try { action(); }
            catch (InvalidDataException) { checks++; return; }
            throw new InvalidDataException("Invalid balanced order or cursor accepted.");
        }

        var tiny = new ProportionalOrder([0,1], [0,0], budget, true);
        if (!tiny.TryTake(out var only, out var last) || only != 1 || !last || tiny.TryTake(out _, out _))
            throw new InvalidDataException("Balanced empty and singleton sources differ.");
        checks++;
        Console.WriteLine("balanced schedule tiny passed");
        Reject(() => Algorithm(plan with { SchemaVersion = 2 }));
        Reject(() => Algorithm(plan with { Schedule = ProportionalSchedule }));
        Reject(() => CorpusSchedule.Validate(v2, 1, plan));
        Reject(() => CorpusSchedule.Validate(v2 with { Algorithm = Algorithm(plan), SchemaVersion = 2, NextSource = 0 }, 1, plan));
        Reject(() => { using var s = new CorpusSchedule(corpus, plan, 1, null, budget, counts); });
        Reject(() => new ProportionalOrder([2,0,2], [0,0,1], budget, true)); // skipped first source
        Reject(() => new ProportionalOrder([4,1], [2,0], budget, true)); // second row before first pass completed
        Reject(() => new ProportionalOrder([4,2], [1,2], budget, true)); // wrong residual midpoint
        Reject(() => new ProportionalOrder([3,3], [1,2], budget, true)); // wrong seeded tie
        Reject(() =>
        {
            using var s = new CorpusSchedule(corpus, plan, 0, null, budget, new Dictionary<string,long> { ["a"]=4, ["c"]=2 });
            s.TryRead(out _); // a zero-count source with a live row must fail before training
        });

        // For counts 3,1,2 the residual counts are 2,0,1. The suffix is
        // therefore a2,c2,a3 regardless of the hashed order of the first three.
        var expected = new string[12];
        var snapshots = new CorpusScheduleCursor[12];
        for (int epoch = 0; epoch < 2; epoch++)
        {
            budget.Check();
            var prefix = FormattableString.Invariant($"{plan.Seed}\n{epoch}\n");
            var rows = counts.Keys.OrderBy(s => Data.Hash(prefix+s), StringComparer.Ordinal)
                .Select(s => s+"1").Concat(new[] { "a2", "c2", "a3" }).ToArray();
            rows.CopyTo(expected, epoch * 6);
        }
        using (var s = new CorpusSchedule(corpus, plan, 0, null, budget, counts))
        {
            for (int i = 0; i < expected.Length; i++)
            {
                budget.Check();
                var saved = s.Snapshot();
                var raw = JsonSerializer.SerializeToUtf8Bytes(saved, CorpusWorkflowJson.Default.CorpusScheduleCursor);
                snapshots[i] = JsonSerializer.Deserialize(raw, CorpusWorkflowJson.Default.CorpusScheduleCursor)!;
                if (saved.SchemaVersion != 3 || saved.NextSource != null || saved.Algorithm != Algorithm(plan) ||
                    CorpusSchedule.Hash(snapshots[i]) != CorpusSchedule.Hash(saved) ||
                    !s.TryRead(out var row) || row.Row.RecordId != expected[i])
                    throw new InvalidDataException("Balanced serialization, first pass or residual order differs.");
                s.CompleteEpoch();
            }
            if (s.TryRead(out _) || s.Snapshot() is not { Epoch: 2, Sources.Length: 0, WithinEpoch: 0 })
                throw new InvalidDataException("Balanced schedule missed epoch EOF.");
            checks++;
        }
        Reject(() => CorpusSchedule.Validate(snapshots[1], 1, baseline with { SchemaVersion=2, Schedule=ProportionalSchedule }));
        var weighted = plan with { SchemaVersion = 4, Schedule = WeightedSchedule };
        Reject(() => CorpusSchedule.Validate(snapshots[1], 1, weighted));
        using (var v4 = new CorpusSchedule(corpus, weighted, 0, null, budget, counts))
        {
            if (!v4.TryRead(out var first) || first.Row.RecordId != expected[0])
                throw new InvalidDataException("Weighted schedule first source differs.");
            v4.CompleteEpoch();
            var cursor = v4.Snapshot();
            Reject(() => CorpusSchedule.Validate(cursor, 1, plan));
            if (CorpusSchedule.Hash(cursor) == CorpusSchedule.Hash(snapshots[1]) ||
                !cursor.Sources!.SequenceEqual(snapshots[1].Sources!))
                throw new InvalidDataException("Recipe must change the identity and preserve physical offsets.");
            using var restored = new CorpusSchedule(corpus, weighted, 1, cursor, budget, counts);
            for (int i = 1; i < expected.Length; i++)
            {
                budget.Check();
                if (!restored.TryRead(out var item) || item.Row.RecordId != expected[i])
                    throw new InvalidDataException("Weighted recovery suffix differs.");
                restored.CompleteEpoch();
            }
            if (restored.TryRead(out _)) throw new InvalidDataException("Weighted epoch exceeded denominator.");
            checks++;
        }
        // A forged prefix can have valid per-source physical positions and the right total.
        var swapped = snapshots[1].Sources!.ToArray();
        swapped[0] = swapped[0] with { Row = 0, Shard = 0, Accepted = 0 };
        swapped[1] = snapshots[2].Sources![1];
        Reject(() => { using var s = new CorpusSchedule(corpus, plan, 1, snapshots[1] with { Sources=swapped }, budget, counts); });
        for (int i = 0; i < expected.Length; i++)
        {
            budget.Check();
            using var s = new CorpusSchedule(corpus, plan, i, snapshots[i], budget, counts);
            for (int j = i; j < expected.Length; j++)
            {
                budget.Check();
                if (!s.TryRead(out var row) || row.Row.RecordId != expected[j])
                    throw new InvalidDataException("Balanced recovery suffix differs.");
                s.CompleteEpoch();
            }
            checks++;
        }
        Console.WriteLine($"balanced schedule checks={checks},fixture only");
        return checks;
    }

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
