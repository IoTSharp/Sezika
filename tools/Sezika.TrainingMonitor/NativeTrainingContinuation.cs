using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed class NativeTrainingContinuation(NativeTrainingRequest initial, ILogger logger)
{
    private const int MaximumStages = 1_000_000;
    private const int MetadataLimit = 64 * 1024;
    private const long TensorLimit = 64L * 1024 * 1024 * 1024;
    private const long DiskReserve = 32L * 1024 * 1024 * 1024;
    private const string BoundedStage = "PASS_bounded_corpus_GPU_phase_saved_only";
    private const string CompletedRun = "PASS_all_requested_corpus_epochs_GPU_saved_only";
    private const string SafeBoundary = "PARTIAL_safe_boundary_checkpoint_saved";
    private readonly string root = Path.GetFullPath(initial.WorkingDirectory);
    private string JournalPath => Path.Combine(root, "native-continuation.json");
    private string? stopPath;
    private string planSha = "";
    private string runId = "";
    private string gpu = "";
    private long records;
    private int epochs;
    private JsonElement inputs;

    internal async Task RunAsync(Action<TrainingStatus> observe, CancellationToken stoppingToken)
    {
        RequireUnlinked(root);
        var lockPath = Path.Combine(root, "native-continuation.lock");
        RequireUnlinked(lockPath);
        using var runLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var phaseUpdates = initial.StageEnd - initial.StartUpdates;
        var nextUpdates = initial.ContinuationStageUpdates ?? phaseUpdates;
        var bootstrap = ReadArguments();
        Require(phaseUpdates is >= 1 and <= MaximumStages && nextUpdates is >= 1 and <= MaximumStages &&
            initial.Global <= 800_000_000 && initial.Attempt <= int.MaxValue - MaximumStages &&
            initial.ExecutableSha256 is not null &&
            long.TryParse(bootstrap["--stage-updates"], NumberStyles.None, CultureInfo.InvariantCulture, out var stageUpdates) &&
            stageUpdates == phaseUpdates && bootstrap["--resident"] == "true" &&
            int.TryParse(bootstrap["--timeout-seconds"], NumberStyles.None, CultureInfo.InvariantCulture, out var trainerSeconds) &&
            trainerSeconds > 0 && trainerSeconds <= initial.TimeoutSeconds, "Continuation stage, resident mode, or deadline differs.");
        var output = DirectChild(bootstrap["--output"]);
        stopPath = DirectChild(bootstrap["--stop-file"]);
        Require(!string.Equals(output, stopPath, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(output, initial.StatusFile, StringComparison.OrdinalIgnoreCase), "Continuation paths overlap.");

        var plan = ReadObject(bootstrap["--plan"]);
        planSha = Hash(plan.Bytes);
        var profile = ReadObject(bootstrap["--profile"]).Value;
        inputs = Field(profile, "Inputs");
        runId = StringField(plan.Value, "RunId");
        gpu = bootstrap["--gpu-uuid"];
        records = NumberField(plan.Value, "TrainRecords");
        epochs = checked((int)NumberField(plan.Value, "Epochs"));
        Require(records is >= 1 and <= 30_000_000 && epochs is >= 1 and <= 64 && records * epochs == initial.Global &&
            StringField(profile, "Status") == "PASS_real_base_corpus_profile_only" &&
            StringField(profile, "RunId") == runId && StringField(profile, "GpuUuid") == gpu &&
            StringField(inputs, "PlanSha256") == planSha &&
            StringField(inputs, "DataManifestSha256") == StringField(plan.Value, "CorpusManifestSha256"),
            "Continuation run, corpus, GPU or profile identity differs.");

        var requestSha = Hash(JsonSerializer.SerializeToUtf8Bytes(initial, NativeTrainingRequestJson.Default.NativeTrainingRequest));
        var journal = await InitializeAsync(bootstrap, requestSha, stoppingToken).ConfigureAwait(false);
        var remaining = journal.DeadlineUtc - DateTimeOffset.UtcNow;
        Require(remaining <= TimeSpan.FromDays(366), "Continuation wall-clock deadline is invalid.");
        TrainingStatus? latestStatus = null;

        void Publish(TrainingStatus status)
        {
            latestStatus = status;
            observe(status with {
                State = status.State is "stage-complete" or "complete" ? "verifying" : status.State,
                Verified = journal.Latest?.Step,
                DeadlineUtc = journal.DeadlineUtc
            });
        }

        for (var count = journal.Count; count < MaximumStages; count++)
        {
            var step = journal.Latest?.Step ?? initial.StartUpdates;
            if (step == initial.Global)
            {
                PublishBoundary("complete", journal, step, observe);
                return;
            }

            var target = step + Math.Min(initial.Global - step, count == 0 ? phaseUpdates : nextUpdates);
            var attempt = checked(initial.Attempt + count);
            var phase = count == 0 ? output : Path.Combine(root, "phase-" + attempt.ToString("D6", CultureInfo.InvariantCulture));
            RequireUnlinked(phase);
            var pending = journal.Pending;
            using var phaseBudget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            remaining = journal.DeadlineUtc - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                phaseBudget.Cancel();
            else if (remaining <= TimeSpan.FromSeconds(initial.TimeoutSeconds))
                phaseBudget.CancelAfter(remaining);
            var token = phaseBudget.Token;
            if (pending)
                PublishBoundary("verifying", journal, step, observe);
            else
            {
                if (File.Exists(stopPath) || token.IsCancellationRequested)
                {
                    PublishBoundary("partial", journal, step, observe);
                    return;
                }
                Require(!Path.Exists(phase), "Continuation stage output already exists.");
                Require(new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace >= DiskReserve,
                    "Free disk space is below the checkpoint reserve.");
                Require(ReadObject(bootstrap["--plan"]).Hash == planSha, "Continuation plan bytes changed.");
                logger.LogInformation("Native training phase {Attempt} from {Start} through {End} / {Global}.",
                    attempt, step, target, initial.Global);
                journal = journal with { Pending = true };
                SaveJournal(journal);
            }

            var status = latestStatus;
            var exit = pending ? 0 : await NativeTrainingWorker.RunAsync(
                NextRequest(phase, journal.Latest?.Directory, step, target, attempt), token, Publish).ConfigureAwait(false);
            status = latestStatus ?? status;
            if (!pending && (status?.State is not ("stage-complete" or "complete" or "partial" or "cancelled") ||
                exit is not (0 or 2 or 130) || status.Saved <= step))
            {
                if (!File.Exists(stopPath) && !token.IsCancellationRequested)
                    throw new InvalidDataException($"Training ended without a recoverable stage result (exit {exit}).");
                return;
            }

            using var verification = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var checkpoint = await VerifyPhaseAsync(phase, step, target, pending ? null : status?.Saved,
                verification.Token).ConfigureAwait(false);
            var retired = journal.Previous;
            journal = journal with { Latest = checkpoint, Previous = journal.Latest, Count = count + 1, Pending = false };
            SaveJournal(journal);
            logger.LogInformation("Native training phase {Attempt} verified and saved at {Step} / {Global}.",
                attempt, checkpoint.Step, initial.Global);
            PruneObsoleteTensorFiles(retired, output, bootstrap.GetValueOrDefault("--resume"));

            var state = checkpoint.Step == initial.Global ? "complete" :
                File.Exists(stopPath) || token.IsCancellationRequested ? "partial" : "resuming";
            PublishBoundary(state, journal, checkpoint.Step, observe);
            if (state != "resuming") return;
        }
        throw new InvalidDataException("Native training continuation exhausted its phase count.");
    }

    private Dictionary<string, string> ReadArguments()
    {
        Require(initial.Arguments.Length % 2 == 1 && initial.Arguments[0] == "train-corpus",
            "Automatic continuation requires a staged train-corpus request.");
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 1; index < initial.Arguments.Length; index += 2)
            Require(arguments.TryAdd(initial.Arguments[index], initial.Arguments[index + 1]), "Duplicate trainer argument.");
        foreach (var key in new[] { "--plan", "--profile", "--output", "--stop-file", "--stage-updates",
            "--resident", "--gpu-uuid", "--timeout-seconds" })
            Require(arguments.ContainsKey(key), $"Missing continuation trainer argument {key}.");
        Require((initial.StartUpdates > 0) == arguments.ContainsKey("--resume"),
            "Initial continuation checkpoint and update count differ.");
        return arguments;
    }

    private async Task<NativeContinuationJournal> InitializeAsync(Dictionary<string, string> bootstrap,
        string requestSha, CancellationToken stoppingToken)
    {
        using var verification = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        verification.CancelAfter(TimeSpan.FromSeconds(120));
        RequireUnlinked(JournalPath);
        if (File.Exists(JournalPath))
        {
            var journal = JsonSerializer.Deserialize(ReadObject(JournalPath).Bytes,
                NativeContinuationJson.Default.NativeContinuationJournal) ??
                throw new InvalidDataException("Continuation journal is empty.");
            Require(journal.RequestSha256 == requestSha && journal.PlanSha256 == planSha &&
                journal.Count is >= 0 and <= MaximumStages &&
                (journal.Latest?.Step ?? 0) >= initial.StartUpdates &&
                (journal.Latest?.Step ?? 0) <= initial.Global, "Continuation journal conflicts with the pinned request.");
            if (journal.Latest is { } latest)
                await VerifyCheckpointAsync(latest.Directory, latest.Step, latest.CheckpointSha256, latest.CursorSha256,
                    verification.Token).ConfigureAwait(false);
            return journal;
        }

        var checkpoint = bootstrap.TryGetValue("--resume", out var resume)
            ? await VerifyCheckpointAsync(resume, initial.StartUpdates, null, null, verification.Token).ConfigureAwait(false)
            : null;
        var fresh = new NativeContinuationJournal(requestSha, planSha, DateTimeOffset.UtcNow.AddDays(365), 0,
            checkpoint, null, false);
        SaveJournal(fresh);
        return fresh;
    }

    private NativeTrainingRequest NextRequest(string output, string? checkpoint, long start, long target, int attempt)
    {
        var arguments = new List<string>(initial.Arguments.Length + 2) { "train-corpus" };
        for (var index = 1; index < initial.Arguments.Length; index += 2)
        {
            var name = initial.Arguments[index];
            if (name == "--resume") continue;
            arguments.Add(name);
            arguments.Add(name switch
            {
                "--output" => output,
                "--stage-updates" => (target - start).ToString(CultureInfo.InvariantCulture),
                _ => initial.Arguments[index + 1]
            });
        }
        if (checkpoint is not null)
            arguments.AddRange(["--resume", checkpoint]);
        return initial with { Arguments = arguments.ToArray(), StartUpdates = start, StageEnd = target, Attempt = attempt };
    }

    private async Task<VerifiedCheckpoint> VerifyPhaseAsync(string output, long previous, long target, long? statusStep,
        CancellationToken token)
    {
        var stage = ReadObject(Path.Combine(output, "training-report.json")).Value;
        var step = NumberField(stage, "CompletedUpdates");
        var state = StringField(stage, "Status");
        var expected = step == initial.Global ? CompletedRun : step == target ? BoundedStage : SafeBoundary;
        Require(step > previous && step <= target && (statusStep is null || statusStep == step) &&
            NumberField(stage, "InitialUpdates") == previous && NumberField(stage, "GlobalUpdates") == initial.Global &&
            NumberField(stage, "StageRequestedUpdates") == target - previous &&
            StringField(stage, "GpuUuid") == gpu && StringField(stage, "RunId") == runId &&
            JsonElement.DeepEquals(Field(stage, "Inputs"), inputs) && state == expected &&
            (state != SafeBoundary || StringField(stage, "StopReason") is "requested_safe_stop" or "checkpoint_deadline_reserve"),
            "Stage report disagrees with requested continuation bounds.");
        var resources = ReadSmall(Path.Combine(output, "resources-reclaimed.txt"));
        Require(System.Text.Encoding.UTF8.GetString(resources).Trim() ==
            "PASS_owned_buffers_modules_restored_and_context_disposed", "Stage CUDA resource receipt differs.");
        var directory = Path.Combine(output, "checkpoint-" + step.ToString("D10", CultureInfo.InvariantCulture));
        return await VerifyCheckpointAsync(directory, step, StringField(stage, "CheckpointReceiptSha256"),
            StringField(stage, "CursorReceiptSha256"), token).ConfigureAwait(false);
    }

    private async Task<VerifiedCheckpoint> VerifyCheckpointAsync(string directory, long step, string? expectedCheckpoint,
        string? expectedCursor, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        var checkpoint = ReadObject(Path.Combine(directory, "checkpoint.json"));
        var cursor = ReadObject(Path.Combine(directory, "corpus-cursor.json"));
        Require(step is > 0 && step <= initial.Global &&
            NumberField(checkpoint.Value, "SchemaVersion") == 1 && NumberField(cursor.Value, "SchemaVersion") == 1 &&
            StringField(checkpoint.Value, "RunId") == runId && StringField(cursor.Value, "RunId") == runId &&
            NumberField(checkpoint.Value, "CompletedUpdates") == step && NumberField(cursor.Value, "CompletedUpdates") == step &&
            NumberField(cursor.Value, "TrainingRecordsPerEpoch") == records && NumberField(cursor.Value, "PlannedEpochs") == epochs &&
            NumberField(cursor.Value, "Epoch") == step / records && NumberField(cursor.Value, "WithinEpoch") == step % records &&
            JsonElement.DeepEquals(Field(checkpoint.Value, "Inputs"), inputs) &&
            JsonElement.DeepEquals(Field(cursor.Value, "Inputs"), inputs) &&
            StringField(cursor.Value, "CheckpointReceiptSha256") == checkpoint.Hash &&
            (expectedCheckpoint is null || expectedCheckpoint == checkpoint.Hash) &&
            (expectedCursor is null || expectedCursor == cursor.Hash), "Checkpoint metadata, cursor or SHA differs.");

        foreach (var (name, pin) in new[] { ("weights.safetensors", "WeightsSha256"), ("moments.safetensors", "MomentsSha256") })
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(directory, name);
            RequireUnlinked(path);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            Require(stream.Length is > 0 and <= TensorLimit, "Checkpoint tensor file bounds differ.");
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
            Require(hash == StringField(checkpoint.Value, pin), $"Checkpoint {name} SHA mismatch.");
        }
        return new(directory, checkpoint.Hash, cursor.Hash, step);
    }

    private void PruneObsoleteTensorFiles(VerifiedCheckpoint? obsolete, string firstOutput, string? seed)
    {
        if (obsolete is null || !Directory.Exists(obsolete.Directory) ||
            (seed is not null && string.Equals(obsolete.Directory, Path.GetFullPath(seed), StringComparison.OrdinalIgnoreCase)))
            return;
        var phase = Path.GetDirectoryName(obsolete.Directory);
        if (phase is null || Path.GetDirectoryName(phase) != root ||
            (phase != firstOutput && !Path.GetFileName(phase).StartsWith("phase-", StringComparison.Ordinal)))
            return;
        try
        {
            RequireUnlinked(phase);
            var report = ReadObject(Path.Combine(phase, "training-report.json")).Value;
            Require(StringField(report, "RunId") == runId && JsonElement.DeepEquals(Field(report, "Inputs"), inputs) &&
                NumberField(report, "CompletedUpdates") == obsolete.Step &&
                StringField(report, "CheckpointReceiptSha256") == obsolete.CheckpointSha256 &&
                StringField(report, "CursorReceiptSha256") == obsolete.CursorSha256, "Retired phase ownership differs.");
            var checkpoints = Directory.EnumerateDirectories(phase, "checkpoint-*", SearchOption.TopDirectoryOnly)
                .Take(4).ToArray();
            Require(checkpoints.Length <= 3, "Retired phase checkpoint count exceeds the bound.");
            foreach (var candidate in checkpoints)
            {
                var checkpoint = ReadObject(Path.Combine(candidate, "checkpoint.json"));
                var cursor = ReadObject(Path.Combine(candidate, "corpus-cursor.json")).Value;
                var step = NumberField(checkpoint.Value, "CompletedUpdates");
                var names = Directory.EnumerateFileSystemEntries(candidate).Take(5).Select(Path.GetFileName)
                    .ToHashSet(StringComparer.Ordinal);
                Require(names.SetEquals(["checkpoint.json", "corpus-cursor.json", "weights.safetensors", "moments.safetensors"]) &&
                    Path.GetFileName(candidate) == "checkpoint-" + step.ToString("D10", CultureInfo.InvariantCulture) &&
                    step <= obsolete.Step && NumberField(cursor, "CompletedUpdates") == step &&
                    StringField(cursor, "CheckpointReceiptSha256") == checkpoint.Hash &&
                    StringField(checkpoint.Value, "RunId") == runId && JsonElement.DeepEquals(Field(checkpoint.Value, "Inputs"), inputs),
                    "Retired four-file checkpoint ownership differs.");
                foreach (var name in new[] { "weights.safetensors", "moments.safetensors" })
                {
                    var file = Path.Combine(candidate, name);
                    RequireUnlinked(file);
                    File.Delete(file);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(error, "Could not prune retired phase checkpoint tensors.");
        }
    }

    private void PublishBoundary(string state, NativeContinuationJournal journal, long step, Action<TrainingStatus> observe)
    {
        var status = new TrainingStatus(state, DateTimeOffset.UtcNow, step, step, initial.Global, initial.Global,
            checked(initial.Attempt + Math.Max(0, journal.Count - (journal.Pending ? 0 : 1))),
            null, null, null, [], "windows-native", Verified: journal.Latest?.Step,
            DeadlineUtc: journal.DeadlineUtc);
        WriteAtomic(initial.StatusFile, JsonSerializer.SerializeToUtf8Bytes(status, MonitorJson.Default.TrainingStatus),
            durable: false);
        observe(status);
    }

    private string DirectChild(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Require(Path.IsPathFullyQualified(path) &&
            string.Equals(Path.GetDirectoryName(fullPath), root, StringComparison.OrdinalIgnoreCase),
            "Continuation stage output and STOP must be direct children of the working directory.");
        RequireUnlinked(fullPath);
        return fullPath;
    }

    private void SaveJournal(NativeContinuationJournal journal) => WriteAtomic(JournalPath,
        JsonSerializer.SerializeToUtf8Bytes(journal, NativeContinuationJson.Default.NativeContinuationJournal), durable: true);

    private static void WriteAtomic(string path, byte[] bytes, bool durable)
    {
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: durable);
            }
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
        }
    }

    private static void RequireUnlinked(string path)
    {
        string? current = Path.GetFullPath(path);
        for (var depth = 0; depth < 64 && current is not null; depth++, current = Path.GetDirectoryName(current))
            Require(!Path.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) == 0,
                "Continuation does not accept reparse-point paths.");
        Require(current is null, "Continuation path depth exceeds the bound.");
    }

    private static byte[] ReadSmall(string path)
    {
        RequireUnlinked(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Require(stream.Length is > 0 and <= MetadataLimit, "Continuation receipt exceeds the metadata bound.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static (JsonElement Value, byte[] Bytes, string Hash) ReadObject(string path)
    {
        var bytes = ReadSmall(path);
        using var document = JsonDocument.Parse(bytes);
        Require(document.RootElement.ValueKind == JsonValueKind.Object, "Continuation receipt must be an object.");
        return (document.RootElement.Clone(), bytes, Hash(bytes));
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static JsonElement Field(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) ? field : throw new InvalidDataException($"Missing receipt field {name}.");
    private static string StringField(JsonElement value, string name) =>
        Field(value, name).GetString() ?? throw new InvalidDataException($"Invalid receipt field {name}.");
    private static long NumberField(JsonElement value, string name) => Field(value, name).GetInt64();
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

internal sealed record NativeContinuationJournal(string RequestSha256, string PlanSha256, DateTimeOffset DeadlineUtc,
    int Count, VerifiedCheckpoint? Latest, VerifiedCheckpoint? Previous, bool Pending);

[JsonSerializable(typeof(NativeContinuationJournal))]
internal sealed partial class NativeContinuationJson : JsonSerializerContext;
