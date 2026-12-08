using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

internal sealed partial class FullTrainingWorker(
    string root, string statusPath, string residentPath, string preparePath, string seedPath,
    string bridgeUnit, bool manageServices)
{
    private const int MaximumStages = 1_000_000;
    private const int MaximumNoProgress = 20;
    private const int MaximumValidationAttempts = 5;
    private const int ValidationSeconds = 80_000;
    private const long DiskReserve = 32L * 1024 * 1024 * 1024;
    private const string VerifiedStatus = "PASS_four_file_sha_cursor_only";
    private const string FinalTrainingStatus = "PASS_all_requested_corpus_epochs_GPU_saved_only";
    private const string ValidationStatus = "PASS_new_process_saved_corpus_GPU_forward_validation_only";

    private readonly string journalPath = Path.Combine(root, "full-training-state.json");
    private readonly string stopPath = Path.Combine(root, "STOP");
    private TrainingPoint[] recent = [];
    private string displayState = "preparing";
    private string serviceState = manageServices ? "paused" : "unmanaged";
    private ServiceReadback? serviceReadback;
    private JsonObject template = null!;
    private JsonObject prepared = null!;
    private CheckpointPins seed = null!;
    private FullTrainingState journal = null!;
    private string planSha = "";
    private string runId = "";
    private long global;
    private int checkpointEvery;
    private int stageUpdates;
    private int stageSeconds;

    internal async Task<int> RunAsync(CancellationToken shutdown)
    {
        if (!OperatingSystem.IsLinux() && !(OperatingSystem.IsWindows() && !manageServices))
            throw new PlatformNotSupportedException("Full training coordination requires Linux services or Windows native mode with service management disabled.");
        using var guard = new FileStream(Path.Combine(root, "full-training.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var token = deadline.Token;
        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
            setup.CancelAfter(TimeSpan.FromMinutes(4));
            await Initialize(setup.Token);
            var remaining = journal.DeadlineUtc - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException("Full run reached its recorded wall-clock deadline.");
            using var wallClock = new Timer(_ =>
            {
                if (DateTimeOffset.UtcNow >= journal.DeadlineUtc)
                    deadline.Cancel();
            }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

            if (journal.ValidationReceipt is not null)
            {
                ReadValidation(journal.ValidationReceipt, journal.Latest);
                displayState = "complete";
                return 0;
            }

            if (journal.Pending is { SystemdUnit: not null } bridge)
            {
                displayState = "training";
                await ObserveBridge(bridge, token);
            }
            if (journal.Pending is { } recovered)
                await FinishStage(recovered, token);
            CleanRetired(token);
            if (!File.Exists(stopPath) && manageServices)
                await PauseGpuServices(token);

            for (var count = journal.Attempts; count < MaximumStages && journal.Latest.Step < global; count++)
            {
                token.ThrowIfCancellationRequested();
                if (File.Exists(stopPath) || journal.NoProgress >= MaximumNoProgress)
                    break;
                if (journal.NoProgress > 0)
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(120, 10 * journal.NoProgress)), token);
                await RunStage(token);
            }

            if (journal.Latest.Step == global && !File.Exists(stopPath))
            {
                for (var validation = journal.ValidationAttempts; validation < MaximumValidationAttempts; validation++)
                {
                    token.ThrowIfCancellationRequested();
                    if (File.Exists(stopPath))
                        break;
                    if (await TryValidateFinal(token))
                    {
                        displayState = "complete";
                        return 0;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(30 * (validation + 1)), token);
                }
            }
            displayState = "partial";
            return 2;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is (TransientGpuProbeException or TimeoutException))
        {
            Console.Error.WriteLine(error);
            displayState = "resuming";
            return 1;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
            OperationCanceledException or TimeoutException or JsonException or ArgumentException or
            UnauthorizedAccessException or FormatException or KeyNotFoundException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine(error);
            displayState = "partial";
            return 2;
        }
        finally
        {
            if (journal is not null)
            {
                if (manageServices && displayState != "resuming")
                    await RestoreGpuServices();
                Publish();
            }
        }
    }

    private async Task Initialize(CancellationToken token)
    {
        RequireExactPath(root);
        if (OperatingSystem.IsLinux() || manageServices)
        {
            if (!Regex.IsMatch(bridgeUnit, @"^[a-z0-9-]{1,96}\.service$", RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100)))
                throw new InvalidDataException("Invalid bridge unit.");
        }
        else if (!string.Equals(bridgeUnit, "windows-native", StringComparison.Ordinal))
            throw new InvalidDataException("Windows native mode requires the windows-native service identity.");
        template = ReadObject(residentPath);
        prepared = ReadObject(preparePath);
        seed = ReadJson(seedPath, ContinuationJson.Default.CheckpointPins);
        var planPath = StringField(template, "PlanPath");
        planSha = StringField(template, "PlanSha256");
        if (Digest(planPath) != planSha || seed.PlanPath != planPath ||
            seed.Inputs.GetProperty("PlanSha256").GetString() != planSha)
            throw new InvalidDataException("The bootstrap request and predecessor require the same pinned plan.");
        var plan = ReadObject(planPath);
        runId = StringField(plan, "RunId");
        global = checked(plan["TrainRecords"]!.GetValue<long>() * plan["Epochs"]!.GetValue<int>());
        if (global is < 2 or > 800_000_000 || StringField(prepared, "RunId") != runId ||
            checked(prepared["TrainRecords"]!.GetValue<long>() * prepared["Epochs"]!.GetValue<int>()) != global)
            throw new InvalidDataException("The full training denominator or prepared run identity differs.");
        stageSeconds = Option("STAGE_SECONDS", template["MaximumSeconds"]!.GetValue<int>(),
            prepared["TransferReserveSeconds"]!.GetValue<int>() + 550,
            Math.Min(prepared["MaximumSeconds"]!.GetValue<int>(), 86_280));
        stageUpdates = Option("STAGE_UPDATES", 32_768, 1, 1_000_000);
        checkpointEvery = Option("CHECKPOINT_EVERY", template["CheckpointEvery"]!.GetValue<int>(), 1,
            plan["CheckpointEvery"]!.GetValue<int>());

        if (File.Exists(journalPath))
        {
            var persisted = ReadJson(journalPath, ContinuationJson.Default.FullTrainingState);
            if (persisted.PlanSha256 != planSha || persisted.RunId != runId || persisted.Global != global ||
                persisted.Latest.Step < 1 || persisted.Latest.Step > global || persisted.Attempts is < 0 or > MaximumStages ||
                persisted.NoProgress is < 0 or > MaximumNoProgress ||
                persisted.ValidationAttempts is < 0 or > MaximumValidationAttempts)
                throw new InvalidDataException("The continuation journal disagrees with the pinned run.");
            ValidateCheckpointPath(persisted.Latest.Directory);
            if (persisted.Previous is { } previous)
                ValidateCheckpointPath(previous.Directory);
            if (persisted.Pending is { } pending)
            {
                ValidateTask(pending.Task);
                if (pending.SystemdUnit is not null && pending.SystemdUnit != bridgeUnit)
                    throw new InvalidDataException("The persisted bootstrap unit differs.");
                if (OperatingSystem.IsWindows() && pending.SystemdUnit is not null)
                    throw new InvalidDataException("Windows native mode cannot resume a Linux systemd bridge.");
            }
            journal = persisted;
            await ReverifyLatest(token);
        }
        else
        {
            var bridge = ValidateTask(StringField(template, "TaskDirectory"));
            var receipt = await Verify(seed, token) ?? throw new InvalidDataException("Bootstrap predecessor did not pass.");
            var first = new VerifiedCheckpoint(seed.Directory, seed.CheckpointSha256, seed.CursorSha256,
                receipt.CompletedUpdates);
            var bound = checked(first.Step + template["StageUpdates"]!.GetValue<long>());
            if (first.Step >= global || bound <= first.Step || bound > global)
                throw new InvalidDataException("The bootstrap stage exceeds the unfinished global plan.");
            var initialUnit = OperatingSystem.IsWindows() && !manageServices ? null : bridgeUnit;
            journal = new(runId, planSha, global, DateTimeOffset.UtcNow.AddDays(365),
                first, null, new(bridge, initialUnit, bound), null, 0, 0, 0, null);
            Persist();
        }
        Console.WriteLine($"run={runId} verified={journal.Latest.Step}/{global} deadline={journal.DeadlineUtc:O}");
        Publish();
    }

    private async Task ReverifyLatest(CancellationToken token)
    {
        if (await Verify(Pins(journal.Latest), token) is { } receipt && receipt.CompletedUpdates == journal.Latest.Step)
            return;
        if (journal.Previous is not { } prior || await Verify(Pins(prior), token) is not { } fallback ||
            fallback.CompletedUpdates != prior.Step)
            throw new InvalidDataException("The latest checkpoint and retained predecessor both failed verification.");
        Console.WriteLine($"Restoring last independently verified predecessor at update {prior.Step}.");
        journal = journal with { Latest = prior, Previous = null, ValidationReceipt = null };
        Persist();
    }

    private async Task RunStage(CancellationToken token)
    {
        await RequireIdleGpu(token);
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < DiskReserve)
            throw new IOException("Free disk space is below the checkpoint reserve.");
        var stage = Path.Combine(root, "stage-" + (journal.Attempts + 1).ToString("D6", CultureInfo.InvariantCulture) +
            "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var task = Path.Combine(stage, "task");
        var bound = Math.Min(global, checked(journal.Latest.Step + stageUpdates));
        var pending = new PendingTrainingStage(task, null, bound);
        var savedBefore = journal.Latest.Step;
        journal = journal with { Pending = pending, Attempts = journal.Attempts + 1 };
        Persist();

        displayState = "resuming";
        recent = [];
        Publish();
        var prep = prepared.DeepClone().AsObject();
        prep["OutputDirectory"] = task;
        try
        {
            if (await RunTool("task", "prepare", stage, prep, 60, token) == 0)
            {
                var request = template.DeepClone().AsObject();
                request["TaskDirectory"] = task;
                request["ResumeDirectory"] = journal.Latest.Directory;
                request["ResumeIdentity"] = JsonNode.Parse(JsonSerializer.Serialize(Pins(journal.Latest),
                    ContinuationJson.Default.CheckpointPins));
                request["StageUpdates"] = bound - journal.Latest.Step;
                request["MaximumSeconds"] = stageSeconds;
                request["CheckpointEvery"] = Math.Max(1, checkpointEvery >> Math.Min(3, journal.NoProgress / 3));
                var requestPath = Path.Combine(stage, "resident-request.json");
                WriteObject(requestPath, request);
                var seconds = stageSeconds + 90;
                var result = await RunObserved(Tooling, pending, TimeSpan.FromSeconds(seconds + 10), token,
                    "task", "resident", "--request", requestPath, "--output", Path.Combine(stage, "resident-result.json"),
                    "--timeout-seconds", seconds.ToString(CultureInfo.InvariantCulture));
                Console.WriteLine($"Attempt {journal.Attempts}, updates {savedBefore}–{bound}, resident exit {result.Code}.");
            }
        }
        catch (TimeoutException error)
        {
            Console.Error.WriteLine($"Attempt {journal.Attempts} reached its wall-clock limit: {error.Message}");
        }
        await FinishStage(pending, token);
        CleanRetired(token);
    }

    private async Task ObserveBridge(PendingTrainingStage pending, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromHours(25));
        for (var observation = 0; observation < 18_000; observation++)
        {
            limit.Token.ThrowIfCancellationRequested();
            if (File.Exists(stopPath))
                RequestStop(pending.Task);
            Observe(pending.Task);
            Publish();
            if (!await UnitActive(pending.SystemdUnit!, limit.Token))
                return;
            await Task.Delay(TimeSpan.FromSeconds(5), limit.Token);
        }
        throw new TimeoutException("Bootstrap observation reached its sample limit.");
    }

    private async Task FinishStage(PendingTrainingStage pending, CancellationToken token)
    {
        var training = TrainingDirectory(pending.Task);
        VerifiedCheckpoint? captured = null;
        if (training is not null)
        {
            foreach (var candidate in Checkpoints(training).OrderByDescending(x => x.Step))
            {
                token.ThrowIfCancellationRequested();
                if (candidate.Step <= journal.Latest.Step)
                    break;
                if (candidate.Step > pending.Bound || !HasFourFiles(candidate.Directory))
                    continue;
                if (candidate.Step == global && !HasFinalPackage(training))
                    continue;
                var verified = new VerifiedCheckpoint(candidate.Directory,
                    Digest(Path.Combine(candidate.Directory, "checkpoint.json")),
                    Digest(Path.Combine(candidate.Directory, "corpus-cursor.json")), candidate.Step);
                if (await Verify(Pins(verified), token) is { } receipt && receipt.CompletedUpdates == verified.Step)
                {
                    captured = verified;
                    break;
                }
            }
        }

        journal = captured is null
            ? journal with { Pending = null, NoProgress = journal.NoProgress + 1, Retired = new(pending.Task, null) }
            : journal with
            {
                Pending = null, Latest = captured, Previous = journal.Latest, NoProgress = 0,
                Retired = new(pending.Task, journal.Previous)
            };
        Persist();
        Console.WriteLine($"Verified update {journal.Latest.Step}/{global}, consecutive attempts without checkpoint advancement {journal.NoProgress}.");
        Publish();
    }

    private async Task<bool> ValidateFinal(CancellationToken token)
    {
        var uuid = StringField(template, "GpuUuid");
        var locks = Path.Combine(Path.GetTempPath(), "sezika-gpu-leases");
        Directory.CreateDirectory(locks);
        using var lease = new FileStream(RequireExactPath(Path.Combine(locks, "gpu-" + uuid.ToLowerInvariant() + ".lock")),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await RequireIdleGpu(token);
        var final = journal.Latest;
        var training = Path.GetDirectoryName(final.Directory)!;
        var validation = EvidenceDirectory("validation");
        var output = Path.Combine(validation, "validation-result.json");
        journal = journal with { ValidationAttempts = journal.ValidationAttempts + 1 };
        Persist();

        if (!HasFinalPackage(training))
            throw new InvalidDataException("The final training package and its completed epoch receipt are required.");
        displayState = "validating";
        var packageSha = Digest(Path.Combine(training, "corpus-package.json"));
        var result = await RunObserved(StringField(template, "TrainerExecutable"), null,
            TimeSpan.FromSeconds(ValidationSeconds + 30), token, "validate-corpus",
            "--plan", seed.PlanPath, "--package", training, "--package-sha", packageSha,
            "--output", output, "--gpu-uuid", uuid,
            "--timeout-seconds", ValidationSeconds.ToString(CultureInfo.InvariantCulture));
        if (result.Code != 0)
            return false;
        ReadValidation(output, final, result.Pid);
        journal = journal with { ValidationReceipt = output };
        Persist();
        return true;
    }

    private async Task<bool> TryValidateFinal(CancellationToken token)
    {
        try { return await ValidateFinal(token); }
        catch (TimeoutException error)
        {
            Console.Error.WriteLine(error);
            return false;
        }
    }

    private bool HasFinalPackage(string training)
    {
        var package = Path.Combine(training, "corpus-package.json");
        var reportPath = Path.Combine(training, "training-report.json");
        if (!File.Exists(package) || !File.Exists(reportPath) ||
            !File.Exists(Path.Combine(training, "resources-reclaimed.txt")))
            return false;
        var report = ReadObject(reportPath);
        var proof = ReadObject(package);
        return StringField(report, "Status") == FinalTrainingStatus &&
            report["CompletedUpdates"]!.GetValue<long>() == global && report["FullCorpusEpochCoverage"]!.GetValue<bool>() &&
            proof["CompletedUpdates"]!.GetValue<long>() == global &&
            StringField(proof, "TrainingReportSha256") == Digest(reportPath);
    }

    private void ReadValidation(string path, VerifiedCheckpoint checkpoint, int? expectedPid = null)
    {
        var receipt = ReadObject(path, 16 * 1024 * 1024);
        var training = Path.GetDirectoryName(checkpoint.Directory)!;
        var report = ReadObject(Path.Combine(training, "training-report.json"));
        var pid = receipt["ProcessId"]!.GetValue<int>();
        var original = receipt["OriginalRows"]!.GetValue<int>();
        var rotated = receipt["RotatedRows"]!.GetValue<int>();
        var counts = receipt["OriginalRowsBySourceAndSplit"]!.AsObject();
        var count = counts.Count is > 0 and <= 256
            ? counts.Sum(entry => entry.Value!.GetValue<int>())
            : 0;
        if (StringField(receipt, "Status") != ValidationStatus || StringField(receipt, "RunId") != runId ||
            StringField(receipt, "PackageSha256") != Digest(Path.Combine(training, "corpus-package.json")) ||
            !string.Equals(StringField(receipt, "GpuUuid"), StringField(template, "GpuUuid"), StringComparison.OrdinalIgnoreCase) ||
            !JsonNode.DeepEquals(JsonNode.Parse(seed.Inputs.GetRawText()), receipt["Inputs"]) ||
            pid < 1 || (expectedPid is not null && pid != expectedPid) || pid == report["ProcessId"]!.GetValue<int>() ||
            original < 1 || original != count || rotated < 0 || rotated > original ||
            receipt["Rows"]!.AsArray().Count != original + rotated ||
            counts.Any(entry => entry.Value!.GetValue<int>() is < 1 or > 32) ||
            !counts.Any(entry => entry.Key.EndsWith("|train", StringComparison.Ordinal)) ||
            !counts.Any(entry => entry.Key.EndsWith("|development", StringComparison.Ordinal)) ||
            receipt["QualityAccepted"]!.GetValue<bool>() || receipt["Calibrated"]!.GetValue<bool>())
            throw new InvalidDataException("Independent final GPU validation receipt differs.");
    }

    private async Task<CheckpointReadback?> Verify(CheckpointPins pins, CancellationToken token)
    {
        ValidateCheckpointPath(pins.Directory);
        var stage = EvidenceDirectory("checkpoint-readback");
        var requestPath = Path.Combine(stage, "verify-request.json");
        var resultPath = Path.Combine(stage, "verify-result.json");
        WriteNew(requestPath, JsonSerializer.SerializeToUtf8Bytes(pins, ContinuationJson.Default.CheckpointPins));
        var result = await RunNative(Tooling, TimeSpan.FromSeconds(130), token, "checkpoint", "verify",
            "--request", requestPath, "--output", resultPath, "--timeout-seconds", "120");
        if (result != 0)
            return null;
        var receipt = ReadJson(resultPath, ContinuationJson.Default.CheckpointReadback);
        if (receipt.Status != VerifiedStatus || receipt.RunId != runId || receipt.PlannedUpdates != global ||
            receipt.CheckpointSha256 != pins.CheckpointSha256 || receipt.CursorSha256 != pins.CursorSha256)
            throw new InvalidDataException("Independent checkpoint receipt identity disagrees with the request.");
        return receipt;
    }

    private CheckpointPins Pins(VerifiedCheckpoint checkpoint) => seed with
    {
        Directory = checkpoint.Directory, CheckpointSha256 = checkpoint.CheckpointSha256,
        CursorSha256 = checkpoint.CursorSha256
    };

    private string Tooling => StringField(template, "BrokerExecutable");

    private void Observe(string task)
    {
        var training = TrainingDirectory(task);
        if (training is null)
            return;
        try
        {
            var log = Path.Combine(Path.GetDirectoryName(training)!, "execution", "stdout.bin");
            using var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = file.Length;
            file.Position = Math.Max(0, length - 32768);
            var bytes = new byte[Math.Min(length, 32768)];
            file.ReadExactly(bytes);
            var points = TrainLine().Matches(Encoding.UTF8.GetString(bytes)).TakeLast(48)
                .Where(match => long.Parse(match.Groups["global"].Value, CultureInfo.InvariantCulture) == global)
                .Select(match => new TrainingPoint(
                    long.Parse(match.Groups["step"].Value, CultureInfo.InvariantCulture),
                    double.Parse(match.Groups["loss"].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups["tokens"].Value, CultureInfo.InvariantCulture),
                    double.Parse(match.Groups["elapsed"].Value, CultureInfo.InvariantCulture)))
                .Where(point => double.IsFinite(point.Loss) && point.Update <= global).ToArray();
            if (points.Length > 0)
                recent = points;
        }
        catch (IOException) { }
    }

    private void Publish()
    {
        var point = recent.LastOrDefault();
        var training = journal.Pending is null ? null : TrainingDirectory(journal.Pending.Task);
        var onDisk = training is null ? 0 : Checkpoints(training).Where(c => HasFourFiles(c.Directory))
            .Select(c => c.Step).DefaultIfEmpty().Max();
        var active = displayState is "training" or "resuming";
        var saved = Math.Max(journal.Latest.Step, onDisk);
        var completed = active ? Math.Max(saved, point?.Update ?? 0) : saved;
        var status = new TrainingStatus(displayState, DateTimeOffset.UtcNow, completed,
            saved, global, global, journal.Attempts,
            point?.Loss, point?.Tokens, point?.ElapsedSeconds, recent, serviceState, serviceReadback,
            journal.Latest.Step, journal.DeadlineUtc, journal.Pending?.Bound);
        AtomicWrite(statusPath, JsonSerializer.SerializeToUtf8Bytes(status, MonitorJson.Default.TrainingStatus), durable: false);
    }

    private void Persist() => AtomicWrite(journalPath,
        JsonSerializer.SerializeToUtf8Bytes(journal, ContinuationJson.Default.FullTrainingState), durable: true);

    [GeneratedRegex(@"^train-corpus updates=(?<step>\d+)/(?<global>\d+),phase_end=\d+,epoch=\d+,tokens=(?<tokens>\d+),loss=(?<loss>[\d.Ee+\-]+),elapsed=(?<elapsed>[\d.]+)s\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant, 100)]
    private static partial Regex TrainLine();
}
