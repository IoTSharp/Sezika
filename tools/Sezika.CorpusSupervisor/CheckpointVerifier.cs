using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Sezika.CorpusSupervisor;

// Independently read the stage after the trainer has exited. The caller pins the
// plan/profile and owns the stage. A retired stage also requires its recorded report SHA.
internal static partial class CheckpointVerifier
{
    private const string Order = ";first=one_per_nonempty_source;then=residual_midpoints;ties=sha256(seed,epoch,source);within_source=manifest_shard_row_order;train_only;no_oversampling;json-unicode-v1;lr=min(1,sqrt(100000/source_total))";
    private const string Recipe = ";choice=choice-sha256-id-cyclic-v1(seed,variant=epoch);boolean_ce(google/civil_comments,google-research-datasets/go_emotions)=(false:1/24,true:1);other_ce=unit";
    private static readonly string[] Payload = ["corpus-cursor.json", "checkpoint.json", "weights.safetensors", "moments.safetensors"];
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    internal readonly record struct Position(long Updates, Heads? Active);
    internal sealed record Isolated(string PlanSha, string ProfileSha, string CheckpointSha, string CursorSha);

    // A checkpoint found in an interrupted stage can be checked against independently
    // pinned files, but never qualifies as a completed stage, a seed, or a prune target.
    internal static Position Verify(string stage, string planPath, string profilePath, string? expectedReportSha,
        CancellationToken cancellation, bool prune = false, Isolated? isolated = null, Position? predecessor = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromMinutes(10));
        var token = budget.Token;
        token.ThrowIfCancellationRequested();
        Require((isolated == null) == (expectedReportSha != null) && (!prune || isolated == null),
            "Expected either a pinned stage report or a read-only checkpoint.");
        stage = Path.TrimEndingDirectorySeparator(stage);
        RequireDirectory(stage, token);
        var identities = new Dictionary<string, Stamp>(StringComparer.Ordinal);
        byte[] Read(string path)
        {
            var stamp = Inspect(path, token);
            Require(stamp.Length is > 0 and <= 1024 * 1024, "Metadata length differs.");
            identities.Add(path, stamp);
            var bytes = new byte[checked((int)stamp.Length)];
            using var stream = File.OpenRead(path);
            stream.ReadExactly(bytes);
            Require(stream.Length == bytes.Length && Inspect(path, token) == stamp, "Metadata changed during verification.");
            return bytes;
        }

        var planBytes = Read(planPath);
        var profileBytes = Read(profilePath);
        byte[]? reportBytes = null;
        if (isolated == null)
        {
            reportBytes = Read(Path.Combine(stage, "training-report.json"));
            Require(Digest(reportBytes).Equals(expectedReportSha, StringComparison.OrdinalIgnoreCase), "Stage report digest differs.");
            Require(planBytes.AsSpan().SequenceEqual(Read(Path.Combine(stage, "run-plan.json"))), "Stage plan changed.");
            var reclaimed = Encoding.UTF8.GetString(Read(Path.Combine(stage, "resources-reclaimed.txt")));
            Require(reclaimed.TrimEnd('\r', '\n') == "PASS_owned_buffers_modules_restored_and_context_disposed", "GPU release receipt missing.");
        }
        else
            Require(Digest(planBytes).Equals(isolated.PlanSha, StringComparison.OrdinalIgnoreCase) &&
                Digest(profileBytes).Equals(isolated.ProfileSha, StringComparison.OrdinalIgnoreCase), "Pinned plan or profile differs.");
        using var planDocument = JsonDocument.Parse(planBytes, Strict);
        using var reportDocument = reportBytes == null ? null : JsonDocument.Parse(reportBytes, Strict);
        using var profileDocument = JsonDocument.Parse(profileBytes, Strict);
        var plan = planDocument.RootElement;
        var report = reportDocument?.RootElement ?? default;
        var profile = profileDocument.RootElement;
        var run = Text(plan, "RunId");
        var gpu = Text(plan, "ExpectedGpuUuid");
        long records = Number(plan, "TrainRecords"), epochs = Number(plan, "Epochs");
        var version = Number(plan, "SchemaVersion");
        var schedule = Text(plan, "Schedule");
        Require(version is 3 or 4 or 5 && schedule == $"source_balanced_v{version}" &&
            Text(plan, "SequenceEncoding") == "json-unicode-v1" && plan.GetProperty("ExperimentalOnly").GetBoolean() &&
            records is >= 2 and <= 50_000_000 && epochs is >= 1 and <= 16, "Unexpected balanced training plan.");
        var batch = BatchSize(version);
        var global = Updates(records, epochs, batch);
        var algorithm = version == 5
            ? schedule + Order.Replace(";lr=", ";loss_scale=", StringComparison.Ordinal) + Recipe + ";batch=8;snli=all6-mean;adamw=active-heads-v1"
            : schedule + Order + (version == 4 ? Recipe : "");
        if (version == 5)
            Require(Number(plan, "Seed") == 17 && Number(profile, "BatchSize") == batch &&
                Number(profile, "PeakOwnedBytes") > 0 && Number(profile, "PeakOwnedBytes") <= Number(plan, "MaximumOwnedBytes"),
                "Unexpected v5 profile or seed.");
        var inputs = profile.GetProperty("Inputs");
        var manifest = Text(plan, "CorpusManifestSha256");
        var order = FormattableString.Invariant($"{algorithm}\n{Number(plan, "Seed")}\n{epochs}\n{records}\n{manifest}\n{Text(plan, "LengthReportSha256")}");
        Require(Text(inputs, "PlanSha256") == Digest(planBytes) && Text(inputs, "DataManifestSha256") == manifest &&
            Text(inputs, "OrderSha256") == Digest(Encoding.UTF8.GetBytes(order)) &&
            Text(profile, "Status") == "PASS_real_base_corpus_profile_only" && Text(profile, "RunId") == run &&
            Text(profile, "GpuUuid") == gpu && Number(profile, "MaximumTokensTested") == Number(plan, "MaximumTokens") &&
            !profile.GetProperty("QualityAccepted").GetBoolean(), "Plan, profile or order differs.");
        long end;
        long[] steps;
        string[] directories;
        if (isolated == null)
        {
            long initial = Number(report, "InitialUpdates"), interval = Number(report, "CheckpointEvery");
            long requested = Number(report, "StageRequestedUpdates");
            end = Number(report, "CompletedUpdates");
            Require(interval is >= 1 and <= 1_000_000 && initial >= 0 && initial < end && end <= global &&
                requested >= end - initial && requested <= global - initial &&
                (predecessor == null || predecessor.Value.Updates == initial), "Unexpected stage range or predecessor.");
            long physical = Records(end, records, batch);
            Require(Text(report, "RunId") == run && Text(report, "GpuUuid") == gpu && Number(report, "GlobalUpdates") == global &&
                Number(report, "CompletedEpochs") == physical / records && Number(report, "WithinEpoch") == physical % records &&
                JsonElement.DeepEquals(report.GetProperty("Inputs"), inputs) && Number(report, "ProcessId") > 0 &&
                report.GetProperty("FullCorpusEpochCoverage").GetBoolean() == (end == global) &&
                !report.GetProperty("Calibrated").GetBoolean() && !report.GetProperty("QualityAccepted").GetBoolean() &&
                double.IsFinite(report.GetProperty("MeanObservedLoss").GetDouble()) &&
                Number(report, "PeakOwnedBytes") <= Number(plan, "MaximumOwnedBytes"), "Inconsistent GPU stage receipt.");
            var status = end == global ? "PASS_all_requested_corpus_epochs_GPU_saved_only" :
                end == initial + requested ? "PASS_bounded_corpus_GPU_phase_saved_only" : "PARTIAL_safe_boundary_checkpoint_saved";
            Require(Text(report, "Status") == status && (!prune || end < global), "Unexpected stage status or attempted final checkpoint retirement.");
            if (version == 5)
                CheckAccounting(report, physical, physical - Records(initial, records, batch), Number(plan, "MaximumTokens"), token);
            // At most one preceding periodic checkpoint is retained by the trainer.
            long prior = (end - 1) / interval * interval;
            steps = prior > initial ? [prior, end] : [end];
            directories = steps.Select(x => Path.Combine(stage, "checkpoint-" + x.ToString("D10", CultureInfo.InvariantCulture))).ToArray();
            CheckEntries(stage, directories, token);
        }
        else
        {
            var name = Path.GetFileName(stage);
            Require(name.Length == 21 && name.StartsWith("checkpoint-", StringComparison.Ordinal), "Expected checkpoint-NNNNNNNNNN.");
            end = long.Parse(name.AsSpan(11), NumberStyles.None, CultureInfo.InvariantCulture);
            Require(end > 0 && end <= global, "Checkpoint outside the plan.");
            steps = [end];
            directories = [stage];
        }
        var buffer = new byte[1024 * 1024];
        for (int i = 0; i < directories.Length; i++)
        {
            var directory = directories[i];
            var step = steps[i];
            var physical = Records(step, records, batch);
            RequireDirectory(directory, token);
            CheckEntries(directory, null, token);
            var cpBytes = Read(Path.Combine(directory, "checkpoint.json"));
            var cursorBytes = Read(Path.Combine(directory, "corpus-cursor.json"));
            var cpSha = Digest(cpBytes);
            if (step == end)
                Require(cpSha.Equals(isolated?.CheckpointSha ?? Text(report, "CheckpointReceiptSha256"), StringComparison.OrdinalIgnoreCase) &&
                    Digest(cursorBytes).Equals(isolated?.CursorSha ?? Text(report, "CursorReceiptSha256"), StringComparison.OrdinalIgnoreCase),
                    "Pinned checkpoint or cursor digest differs.");
            using var cpDocument = JsonDocument.Parse(cpBytes, Strict);
            using var cursorDocument = JsonDocument.Parse(cursorBytes, Strict);
            var cp = cpDocument.RootElement;
            var cursor = cursorDocument.RootElement;
            Require(Number(cp, "SchemaVersion") == 1 && Number(cursor, "SchemaVersion") == (version == 5 ? 2 : 1) &&
                Text(cp, "RunId") == run && Text(cursor, "RunId") == run &&
                Number(cp, "CompletedUpdates") == step && Number(cursor, "CompletedUpdates") == step &&
                JsonElement.DeepEquals(cp.GetProperty("Inputs"), inputs) && JsonElement.DeepEquals(cursor.GetProperty("Inputs"), inputs) &&
                Text(cursor, "CheckpointReceiptSha256") == cpSha && Text(cursor, "ScheduleAlgorithm") == algorithm,
                "Checkpoint/cursor identity differs.");
            var inner = cursor.GetProperty("Schedule");
            Require(Number(inner, "SchemaVersion") == 3 && Text(inner, "Algorithm") == algorithm && Number(inner, "Completed") == physical &&
                !inner.TryGetProperty("NextSource", out _) && Digest(Encoding.UTF8.GetBytes(inner.GetRawText())) == Text(cp, "CorpusScheduleSha256"),
                "Physical schedule digest differs.");
            foreach (var part in new[] { cursor, inner })
                Require(Number(part, "TrainingRecordsPerEpoch") == records && Number(part, "PlannedEpochs") == epochs &&
                    Number(part, "Epoch") == physical / records && Number(part, "WithinEpoch") == physical % records, "Epoch position differs.");
            CheckSources(inner, physical % records, Number(plan, "Seed"), physical / records, token);
            if (version == 5)
            {
                var active = Heads.Read(cp);
                Require(active == Heads.Read(inner) && (isolated != null || step != end || active == Heads.Read(report)),
                    "AdamW head counters differ across the checkpoint, schedule and stage.");
                active.Check(step, predecessor);
                predecessor = new Position(step, active);
            }
            foreach (var (file, field) in new[] { ("weights.safetensors", "WeightsSha256"), ("moments.safetensors", "MomentsSha256") })
            {
                var path = Path.Combine(directory, file);
                var stamp = Inspect(path, token);
                identities.Add(path, stamp);
                Require(stamp.Length is > 0 and <= 4L * 1024 * 1024 * 1024, "Unexpected tensor file length.");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var stream = File.OpenRead(path);
                // At most 4096 blocks per file, with progress every 512 MiB.
                for (long offset = 0; offset < stamp.Length; offset += buffer.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(stamp.Length - offset, buffer.Length);
                    stream.ReadExactly(buffer.AsSpan(0, count));
                    hash.AppendData(buffer, 0, count);
                    if ((offset + count) % (512 * 1024 * 1024) == 0 || offset + count == stamp.Length)
                        Console.WriteLine($"checkpoint={step} verifying={file} bytes={offset + count}/{stamp.Length}");
                }
                Require(stream.Length == stamp.Length && Convert.ToHexStringLower(hash.GetHashAndReset()) == Text(cp, field),
                    "Tensor digest or length differs.");
            }
        }

        // Validate the entire set before the first unlink. Nothing else in the stage
        // is a deletion target. Never recursively remove a directory.
        if (isolated == null) CheckEntries(stage, directories, token);
        foreach (var directory in directories) CheckEntries(directory, null, token);
        foreach (var (file, stamp) in identities)
            Require(Inspect(file, token) == stamp, "File replaced during independent readback.");
        if (prune)
        {
            foreach (var directory in directories)
            {
                foreach (var name in Payload)
                {
                    var file = Path.Combine(directory, name);
                    Require(Inspect(file, token) == identities[file], "Retirement file identity changed.");
                    File.Delete(file);
                }
                RequireDirectory(directory, token);
                Directory.Delete(directory, false);
            }
        }
        return new Position(end, version == 5 ? predecessor?.Active : null);
    }

    private static void CheckSources(JsonElement schedule, long within, long seed, long epoch, CancellationToken token)
    {
        var sources = schedule.GetProperty("Sources");
        Require(sources.GetArrayLength() <= 128 && (sources.GetArrayLength() == 0) == (within == 0), "Schedule source count differs.");
        long accepted = 0;
        string? previous = null;
        foreach (var source in sources.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string name = Text(source, "Source");
            var key = Digest(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{seed}\n{epoch}\n{name}")));
            long count = Number(source, "Accepted");
            Require(string.CompareOrdinal(previous, key) < 0 && Number(source, "Shard") is >= 0 and <= 4096 &&
                Number(source, "Row") is >= 0 and <= 50_000 && count >= 0 && count <= within - accepted &&
                (name != "samatv256/jev-decisions-v1" || count == 0), "Unexpected physical source position.");
            accepted += count;
            previous = key;
        }
        Require(accepted == within, "Physical source counts differ from the global cursor.");
    }

    private static void CheckEntries(string root, string[]? expectedDirectories, CancellationToken token)
    {
        RequireDirectory(root, token);
        int limit = expectedDirectories == null ? 4 : 256;
        int count = 0, matches = 0;
        foreach (string path in Directory.EnumerateFileSystemEntries(root).Take(limit + 1))
        {
            token.ThrowIfCancellationRequested();
            Require(++count <= limit, "Unexpected stage or checkpoint entries.");
            var name = Path.GetFileName(path);
            if (expectedDirectories == null)
                Require(Payload.Contains(name, StringComparer.Ordinal), "Unknown checkpoint content.");
            else if (name.StartsWith("checkpoint-", StringComparison.Ordinal))
            {
                Require(expectedDirectories.Contains(path, StringComparer.Ordinal), "Unknown checkpoint directory.");
                matches++;
            }
        }
        Require(expectedDirectories == null ? count == 4 : matches == expectedDirectories.Length, "Incomplete stage or checkpoint.");
    }

    private static void RequireDirectory(string path, CancellationToken token)
    {
        Require(Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path && Path.GetPathRoot(path) != path,
            "Expected a canonical absolute directory.");
        string? current = path;
        for (var depth = 0; current != null && depth < 64; depth++, current = Path.GetDirectoryName(current))
        {
            token.ThrowIfCancellationRequested();
            Require((File.GetAttributes(current) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory,
                "Linked or missing directory component.");
        }
        Require(current == null, "Directory depth exceeded.");
    }

    private readonly record struct Stamp(long Length, long Time, uint Nanoseconds, ulong Device, ulong Inode);

    private static Stamp Inspect(string path, CancellationToken token)
    {
        RequireDirectory(Path.GetDirectoryName(path)!, token);
        if (OperatingSystem.IsLinux())
        {
            // Linux statx UAPI, AT_SYMLINK_NOFOLLOW | AT_NO_AUTOMOUNT. Reject
            // FIFOs/devices and multiple hard links before opening any payload.
            const uint mask = 0x385; // TYPE | NLINK | CTIME | INO | SIZE
            Require(Statx(-100, path, 0x900, mask, out var info) == 0 && (info.Mask & mask) == mask &&
                (info.Mode & 0xf000) == 0x8000 && info.Links == 1, "Expected a single-link regular file.");
            return new(checked((long)info.Size), info.Seconds, info.Nanoseconds, info.Device, info.Inode);
        }
        var file = new FileInfo(path);
        Require(file.Exists && (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) == 0,
            "Expected a regular file.");
        return new(file.Length, file.LastWriteTimeUtc.Ticks, 0, 0, 0);
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(96)] public long Seconds;
        [FieldOffset(104)] public uint Nanoseconds;
        [FieldOffset(136)] public ulong Device;
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int directory, string path, int flags, uint mask, out LinuxStat info);

    private static long Number(JsonElement element, string name) => element.GetProperty(name).GetInt64();
    private static string Text(JsonElement element, string name) =>
        element.GetProperty(name).GetString() is { Length: > 0 } value ? value : throw new InvalidDataException(name);
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Require(bool condition, string error)
    {
        if (!condition) throw new InvalidDataException(error);
    }
}
