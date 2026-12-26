using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Sezika.CorpusSupervisor;

// Linux only. Run inside a dedicated systemd scope with KillMode=control-group.
// The invocation owns only its fresh series. The seed stage is never pruned.
try
{
    CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    if (args is ["check"]) { Series.Check(); return 0; }
    if (args is ["verify", var stage, var plan, var profile, var reportSha])
    {
        Console.WriteLine($"verified={CheckpointVerifier.Verify(stage, plan, profile, reportSha, CancellationToken.None).Updates}");
        return 0;
    }
    if (args is ["verify-checkpoint", var directory, var planPath, var planSha, var profilePath, var profileSha,
                 var checkpointSha, var cursorSha])
    {
        var position = CheckpointVerifier.Verify(directory, planPath, profilePath, null, CancellationToken.None,
            isolated: new(planSha, profileSha, checkpointSha, cursorSha));
        Console.WriteLine($"checkpoint_only={position.Updates} stage_verified=false optimizer_restore=NOT_RUN");
        return 0;
    }
    if (args is not ["run", var root, var identity, var profileHash, var auditHash, var seed,
                     var seedReport, var seriesName, var seconds, var stages, var size])
        throw new ArgumentException("run root planSha profileSha unicodeSha seedStage reportSha freshSeries seconds stages stageUpdates");
    using var series = new Series(root, identity, profileHash, auditHash, seed, seedReport, seriesName,
        int.Parse(seconds), int.Parse(stages), int.Parse(size));
    return series.Run();
}
catch (Exception e) { Console.Error.WriteLine(e); return 1; }

internal sealed class Series : IDisposable
{
    private sealed record LedgerEntry(long Updates, string Stage, string Report, string Cursor);

    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 65536 };
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly string root, plan, profile, trainer, seed, reportHash, series, stop, cancel;
    private readonly string planHash, profileHash, auditHash;
    private readonly int seconds, stages, size;
    private readonly CancellationTokenSource deadline;
    private const long TrainRecords = 14_592_720;
    private const long GiB = 1L << 30;
    private int Remaining => seconds - (int)Math.Ceiling(watch.Elapsed.TotalSeconds);

    internal Series(string root, string planHash, string profileHash, string auditHash, string seed,
        string reportHash, string name, int seconds, int stages, int size)
    {
        Need(OperatingSystem.IsLinux() && Path.IsPathFullyQualified(root) && Path.GetFullPath(root) == root &&
             Path.IsPathFullyQualified(seed) && Path.GetFullPath(seed) == seed &&
             name.Length is > 0 and <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') &&
             seconds is >= 1800 and <= 6480000 && stages is >= 1 and <= 1024 && size is >= 1 and <= 1000000,
             "Invalid bounds or noncanonical directory.");
        this.root = root;
        this.planHash = planHash;
        this.profileHash = profileHash;
        this.auditHash = auditHash;
        this.seed = seed;
        this.reportHash = reportHash;
        this.seconds = seconds;
        this.stages = stages;
        this.size = size;
        // CancellationTokenSource timers have a shorter maximum than the full run.
        // Every stage uses its own short timer plus the monotonic global deadline.
        deadline = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(seconds, 86400)));
        series = Path.Combine(root, name);
        plan = Path.Combine(root, "plan.json");
        profile = Path.Combine(root, "profile/profile.json");
        trainer = Path.Combine(root, "Trainer");
        stop = Path.Combine(root, "STOP");
        cancel = Path.Combine(root, "CANCEL");
    }

    internal static void Check()
    {
        using var timer = new CancellationTokenSource(2000);
        CheckpointVerifier.CheckBatch(timer.Token);
        CheckpointVerifier.CheckSerialExecution();
        CheckSerialDevelopment();
        var totalV5 = CheckpointVerifier.Updates(TrainRecords, 1, CheckpointVerifier.BatchSize(5));
        Need(totalV5 == 1_824_090 && CheckpointVerifier.Records(totalV5, TrainRecords, 8) == TrainRecords,
            "Full training denominator differs.");
        for (int i = 0; i < 2; i++)
        {
            timer.Token.ThrowIfCancellationRequested();
            Need(Bound(TrainRecords - 2 + i, 4, TrainRecords) == 2 - i &&
                Bound(totalV5 - 2 + i, 4, totalV5) == 2 - i, "Final stage exceeded denominator.");
        }
        Need(Bound(256, 1, TrainRecords) == 1 && Bound(totalV5, 8, totalV5) == 0 &&
            Bound(259, 65536, totalV5) == 3837 && Unhealthy(3, 90) &&
            Unhealthy(0, 31) && !Unhealthy(2, 40), "Safety boundaries differ.");
        Need(CanRetire(true, true, 2) && !CanRetire(true, false, 2) && !CanRetire(true, true, 1) &&
             CanRetire(false, false, 3) && !CanRetire(false, true, 2), "Retention policy changed.");
        Console.WriteLine("PASS serial execution, development receipt and retention policy checks only");
        Console.WriteLine("PASS arithmetic, v5 accounting, head counter and guard checks only");
    }

    private static int Bound(long done, int width, long total) =>
        checked((int)Math.Min(total - done, width >= 4096 && done < 4096 ? 4096 - done : width));
    private static bool Unhealthy(int consecutive, long freeGiB) => consecutive >= 3 || freeGiB < 32;
    private static bool CanRetire(bool serial, bool evaluated, int count) =>
        serial ? evaluated && count > 1 : count > 2;
    private bool RetirementWindow() => Remaining > 1200 && !Path.Exists(cancel) && !Path.Exists(stop);
    private static void Need(bool valid, string message) { if (!valid) throw new InvalidDataException(message); }
    private static bool IsHash(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    private static string Hash(string path)
    {
        using var f = File.OpenRead(path);
        Need(f.Length is > 0 and < 134217728, "Unexpected input size.");
        return Convert.ToHexStringLower(SHA256.HashData(f));
    }
    private static JsonElement Read(string file)
    {
        Need(new FileInfo(file).Length is > 0 and <= 1048576, "Metadata length differs.");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file), new JsonDocumentOptions { AllowDuplicateProperties = false });
        return doc.RootElement.Clone();
    }

    private int Inputs()
    {
        var audit = Path.Combine(root, "unicode.json");
        Need(Hash(plan) == planHash && Hash(profile) == profileHash && Hash(audit) == auditHash, "Inputs changed.");
        var p = Read(plan);
        var a = Read(audit);
        var pr = Read(profile);
        int version = p.GetProperty("SchemaVersion").GetInt32();
        Need(p.GetProperty("Epochs").GetInt32() == 1 && p.GetProperty("TrainRecords").GetInt64() == TrainRecords &&
             p.GetProperty("MaximumOwnedBytes").GetInt64() <= 14 * GiB &&
             p.GetProperty("MaximumTokens").GetInt32() == 8192 &&
             p.GetProperty("TrainerSha256").GetString() == Hash(trainer) &&
             a.GetProperty("CompleteUnicodeScan").GetBoolean() && a.GetProperty("Train").GetInt64() == TrainRecords &&
             a.GetProperty("ShardEofs").GetInt32() == 353 && a.GetProperty("Development").GetInt32() == 1619168 &&
             a.GetProperty("Family").GetProperty("SplitOverlap").GetInt64() == 0 &&
             a.GetProperty("OriginalTokenSequence").GetProperty("SplitOverlap").GetInt64() == 0 &&
             a.GetProperty("LongestTokens").GetInt32() <= 8192 &&
             a.GetProperty("TokenizerSha256").GetString() == pr.GetProperty("Inputs").GetProperty("TokenizerSha256").GetString(),
             "Complete private training admission differs.");
        foreach (var field in new[] { "SequenceEncoding", "CorpusManifestSha256", "CorpusBindingsSha256", "LengthReportSha256", "MaximumTokens" })
            Need(JsonElement.DeepEquals(p.GetProperty(field), a.GetProperty(field)), $"Audit field {field} differs.");
        return version;
    }

    private long Free() => new DriveInfo(root).AvailableFreeSpace / GiB;

    private bool Healthy()
    {
        var clock = Stopwatch.StartNew();
        try
        {
            var bytes = http.GetByteArrayAsync("http://127.0.0.1:5237/health", deadline.Token).GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(bytes);
            bool ok = doc.RootElement.GetProperty("status").GetString() == "ok" &&
                      doc.RootElement.GetProperty("device").GetProperty("online").GetBoolean();
            Console.WriteLine($"health_utc={DateTime.UtcNow:O} ok={ok} ms={clock.ElapsedMilliseconds} free_gib={Free()}");
            return ok && clock.ElapsedMilliseconds < 1500;
        }
        catch (Exception e) { Console.WriteLine($"health_failure={e.GetType().Name}"); return false; }
    }

    private void GuardStop(string reason)
    {
        if (!Path.Exists(stop))
        {
            using var file = new FileStream(stop, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(file);
            writer.WriteLine($"{DateTime.UtcNow:O} {reason}");
        }
    }

    private int Execute(int limit, params string[] argv)
    {
        Need(!Path.Exists(cancel) && !Path.Exists(stop) && Free() >= 40 && Healthy(), "Stop, disk or health gate.");
        var executable = argv[0] == "evaluate" ? Path.Combine(root, "Clean") : trainer;
        var start = new ProcessStartInfo(executable) { WorkingDirectory = root, UseShellExecute = false };
        foreach (var arg in argv) start.ArgumentList.Add(arg);
        if (executable == trainer) start.ArgumentList.Add("--timeout-seconds");
        start.ArgumentList.Add(limit.ToString());
        if (executable == trainer) start.ArgumentList.Add("--cancel-file");
        start.ArgumentList.Add(cancel);
        using var child = Process.Start(start) ?? throw new IOException("Trainer did not start.");
        var clock = Stopwatch.StartNew();
        Console.WriteLine($"parent={Environment.ProcessId} child={child.Id} birth={child.StartTime.ToUniversalTime():O} exe={executable} argv={string.Join(' ', start.ArgumentList)}");
        int failures = 0;
        // Normal completion reaps the child. On a hung or failed child the main
        // process exits nonzero and systemd reclaims this one isolated cgroup.
        for (int polls = 0; polls < (limit + 150) / 15 + 2 && clock.Elapsed.TotalSeconds < limit + 150; polls++)
        {
            if (child.WaitForExit(15000))
            {
                Need(child.ExitCode == 0, $"Process {child.Id} returned {child.ExitCode}.");
                return child.Id;
            }
            if (Path.Exists(cancel)) throw new OperationCanceledException("CANCEL");
            failures = Healthy() ? 0 : failures + 1;
            if (Unhealthy(failures, Free()) || Remaining < 600 || clock.Elapsed.TotalSeconds > limit)
                GuardStop($"consecutive_failures={failures} remaining={Remaining} free_gib={Free()}");
        }
        throw new TimeoutException("Stage cleanup deadline exceeded.");
    }

    private JsonElement Baseline(int version)
    {
        var baselinePath = Path.Combine(root, version == 5 ? "clean-v5.json" : "clean-v4.json");
        Need(Hash(baselinePath) == Environment.GetEnvironmentVariable("SEZIKA_BASELINE_SHA256"), "Baseline digest differs.");
        var baseline = Read(baselinePath);
        Need(Hash(Path.Combine(root, "Clean")) == baseline.GetProperty("EvaluatorSha256").GetString() &&
             baseline.GetProperty("UnicodeAuditSha256").GetString() == auditHash &&
             baseline.GetProperty("Inputs").GetProperty("PlanSha256").GetString() == planHash,
             "Clean evaluator or baseline identity differs.");
        if (version == 5)
            Need(baseline.GetProperty("Status").GetString() == "PASS_state_disjoint_development_GPU_forward_only" &&
                 JsonElement.DeepEquals(baseline.GetProperty("Inputs"), Read(profile).GetProperty("Inputs")) &&
                 baseline.GetProperty("TrainerSha256").GetString() == Hash(trainer) &&
                 baseline.GetProperty("StateOverlapFileSha256").GetString() == Hash(Path.Combine(root, "unicode.json.state-overlap.sha256")) &&
                 baseline.GetProperty("SampleRows").GetInt32() == 544 && baseline.GetProperty("AdaptationUpdates").GetInt32() == 0 &&
                 !baseline.GetProperty("Calibrated").GetBoolean() && !baseline.GetProperty("QualityAccepted").GetBoolean(),
                 "Invalid v5 development baseline.");
        return baseline;
    }

    private static void RequireSerialDevelopment(JsonElement dev, JsonElement baseline, CheckpointVerifier.Position position)
    {
        if (position.Serial is not { } endpoint) return;
        double ce = dev.GetProperty("SourceMacroCrossEntropy").GetDouble();
        Need(dev.GetProperty("Status").GetString() == "PASS_state_disjoint_development_GPU_forward_only" &&
             dev.GetProperty("RunId").GetString() == endpoint.RunId &&
             dev.GetProperty("Updates").GetInt64() == position.Updates &&
             dev.GetProperty("GpuUuid").GetString() == endpoint.GpuUuid &&
             dev.GetProperty("TrainerSha256").GetString() == endpoint.TrainerSha256 &&
             dev.GetProperty("CursorSha256").GetString() == endpoint.CursorSha256 &&
             dev.GetProperty("CheckpointSha256").GetString() == endpoint.CheckpointSha256 &&
             dev.GetProperty("WeightsSha256").GetString() == endpoint.WeightsSha256 &&
             dev.GetProperty("MomentsSha256").GetString() == endpoint.MomentsSha256 &&
             JsonElement.DeepEquals(dev.GetProperty("Inputs"), baseline.GetProperty("Inputs")) &&
             dev.GetProperty("EvaluatorSha256").GetString() == baseline.GetProperty("EvaluatorSha256").GetString() &&
             dev.GetProperty("UnicodeAuditSha256").GetString() == baseline.GetProperty("UnicodeAuditSha256").GetString() &&
             dev.GetProperty("StateOverlapFileSha256").GetString() == baseline.GetProperty("StateOverlapFileSha256").GetString(),
             "Serial development identity differs from the verified stage or pinned evaluator.");
        Need(dev.GetProperty("ProcessId").GetInt32() > 0 && double.IsFinite(ce) && ce >= 0 &&
             dev.GetProperty("SampleSha256").GetString() is { Length: 64 } sample && sample.All(char.IsAsciiHexDigitLower) &&
             sample == baseline.GetProperty("SampleSha256").GetString() &&
             dev.GetProperty("OriginalForwards").GetInt32() == 544 && dev.GetProperty("RotatedForwards").GetInt32() == 321 &&
             dev.GetProperty("ValidationPerSource").GetInt32() == 32 && dev.GetProperty("DevelopmentRecords").GetInt64() == 1_619_168 &&
             dev.GetProperty("SampleRows").GetInt32() == 544 && dev.GetProperty("AdaptationUpdates").GetInt32() == 0 &&
             !dev.GetProperty("Calibrated").GetBoolean() && !dev.GetProperty("QualityAccepted").GetBoolean(),
             "Invalid serial development sample, process or assessment.");
    }

    private static void CheckSerialDevelopment()
    {
        using var doc = JsonDocument.Parse("""
            {"Status":"PASS_state_disjoint_development_GPU_forward_only","RunId":"trial","Updates":37,"GpuUuid":"gpu",
             "TrainerSha256":"trainer","CursorSha256":"cursor","CheckpointSha256":"checkpoint",
             "WeightsSha256":"weights","MomentsSha256":"moments","Inputs":{},"EvaluatorSha256":"clean",
             "UnicodeAuditSha256":"audit","StateOverlapFileSha256":"overlap","SourceMacroCrossEntropy":1.0,
             "SampleSha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
             "ProcessId":2,"OriginalForwards":544,"RotatedForwards":321,"ValidationPerSource":32,
             "DevelopmentRecords":1619168,"SampleRows":544,"AdaptationUpdates":0,"Calibrated":false,"QualityAccepted":false}
            """);
        var receipt = doc.RootElement;
        var endpoint = new CheckpointVerifier.SerialEndpoint("trial", "gpu", "trainer", "cursor", "checkpoint", "weights", "moments");
        var position = new CheckpointVerifier.Position(37, null, endpoint);
        RequireSerialDevelopment(receipt, receipt, position);
        void Reject(CheckpointVerifier.Position changed)
        {
            try { RequireSerialDevelopment(receipt, receipt, changed); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("A serial development receipt from a different stage was accepted.");
        }
        Reject(position with { Updates = 38 });
        Reject(position with { Serial = endpoint with { CursorSha256 = "different" } });
        Reject(position with { Serial = endpoint with { MomentsSha256 = "different" } });
        Reject(position with { Serial = endpoint with { TrainerSha256 = "different" } });
        Reject(position with { Serial = endpoint with { GpuUuid = "different" } });
        Reject(position with { Serial = endpoint with { RunId = "other" } });
    }

    private void Evaluate(string stage, CheckpointVerifier.Position position, JsonElement report, int version)
    {
        long done = position.Updates;
        var baseline = Baseline(version);
        var dest = Path.Combine(stage, "development.json");
        var cursor = report.GetProperty("CursorReceiptSha256").GetString()!;
        var pid = Execute(1200, "evaluate", plan, planHash, trainer, Path.Combine(stage, $"checkpoint-{done:D10}"),
                          cursor, Path.Combine(root, "unicode.json"), auditHash, dest);
        var dev = Read(dest);
        RequireSerialDevelopment(dev, baseline, position);
        var ce = dev.GetProperty("SourceMacroCrossEntropy").GetDouble();
        Need(dev.GetProperty("SampleSha256").GetString() == baseline.GetProperty("SampleSha256").GetString() &&
             dev.GetProperty("CursorSha256").GetString() == cursor && dev.GetProperty("ProcessId").GetInt32() == pid &&
             dev.GetProperty("Updates").GetInt64() == done && dev.GetProperty("AdaptationUpdates").GetInt32() == 0 &&
             dev.GetProperty("SampleRows").GetInt32() == 544 && double.IsFinite(ce) && ce >= 0,
             "Independent development evaluation differs.");
        Console.WriteLine($"development={done} source_macro_ce={ce:R} sha={Hash(dest)}");
    }

    private List<LedgerEntry> ReadLedger()
    {
        var path = Path.Combine(series, "verified.tsv");
        Need(File.Exists(path), "Existing series ledger missing.");
        var entries = new List<LedgerEntry>();
        foreach (var line in File.ReadLines(path))
        {
            Need(entries.Count < stages, "Existing series ledger exceeds the stage limit.");
            var fields = line.Split('\t');
            Need(fields.Length == 5 && fields[0].Length > 0, "Existing series ledger format differs.");
            Need(long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var updates) && updates > 0,
                "Existing series ledger update count differs.");
            var stage = fields[2];
            Need(Path.IsPathFullyQualified(stage) && Path.GetFullPath(stage) == stage &&
                 stage.StartsWith(series + Path.DirectorySeparatorChar, StringComparison.Ordinal),
                "Existing series ledger stage differs.");
            Need(IsHash(fields[3]) && IsHash(fields[4]), "Existing series ledger digest differs.");
            Need(entries.Count == 0 || entries[^1].Updates < updates, "Existing series ledger is not increasing.");
            entries.Add(new LedgerEntry(updates, stage, fields[3], fields[4]));
        }
        Need(entries.Count > 0, "Existing series ledger is empty.");
        Need(Directory.Exists(entries[^1].Stage), "Existing series last verified stage is missing.");
        return entries;
    }

    private int NextStageIndex()
    {
        var highest = 0;
        foreach (var directory in Directory.EnumerateDirectories(series, "stage-*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(directory);
            if (name.Length == 10 && int.TryParse(name.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                highest = Math.Max(highest, index);
        }
        return checked(highest + 1);
    }

    internal int Run()
    {
        using var mutex = new FileStream(Path.Combine(root, "supervisor.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Need(!Path.Exists(cancel) && !Path.Exists(stop), "Existing control marker.");
        int version = Inputs();
        int batch = CheckpointVerifier.BatchSize(version);
        long total = CheckpointVerifier.Updates(TrainRecords, 1, batch);
        bool existingSeries = Path.Exists(series);
        List<LedgerEntry>? entries = null;
        CheckpointVerifier.Position position;
        string previous;
        int firstStage;
        var keep = new Queue<(string Stage, string Report)>();
        if (existingSeries)
        {
            entries = ReadLedger();
            var last = entries[^1];
            position = CheckpointVerifier.Verify(last.Stage, plan, profile, last.Report, deadline.Token);
            Need(position.Updates == last.Updates, "Existing series last verified stage differs.");
            previous = last.Stage;
            firstStage = NextStageIndex();
            Need(firstStage <= stages, "Existing series has no remaining stage slot.");
            foreach (var entry in entries)
            {
                if (Directory.Exists(entry.Stage) && File.Exists(Path.Combine(entry.Stage, "development.json")))
                    keep.Enqueue((entry.Stage, entry.Report));
                while (keep.Count > 2) keep.Dequeue();
            }
            Console.WriteLine($"resumed={position.Updates} stage={previous} next_stage={firstStage}");
        }
        else
        {
            position = CheckpointVerifier.Verify(seed, plan, profile, reportHash, deadline.Token);
            previous = seed;
            firstStage = 1;
            Directory.CreateDirectory(series);
        }
        var done = position.Updates;
        if (version == 5 && done < total && !existingSeries)
        {
            var baseline = Baseline(version);
            RequireSerialDevelopment(baseline, baseline, position);
        }
        using var ledger = new StreamWriter(new FileStream(Path.Combine(series, "verified.tsv"),
            existingSeries ? FileMode.Append : FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        for (int index = firstStage; index <= stages && done < total && Remaining >= 1500; index++)
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(86400, Remaining)));
            if (Path.Exists(stop) || Path.Exists(cancel)) break;
            Need(Inputs() == version, "Plan version changed.");
            string stage = Path.Combine(series, $"stage-{index:D4}");
            int count = Bound(done, size, total);
            var checkpoint = Path.Combine(previous, $"checkpoint-{done:D10}");
            // Reserve up to 150 seconds for the child to exit and ten minutes for
            // independent checkpoint verification before the series deadline.
            var pid = Execute(Math.Min(21600, Remaining - 780), "train-corpus", "--plan", plan, "--profile", profile,
                "--resume", checkpoint, "--stage-updates", count.ToString(), "--stop-file", stop, "--output", stage);
            var path = Path.Combine(stage, "training-report.json");
            string sha = Hash(path);
            var report = Read(path);
            Need(report.GetProperty("InitialUpdates").GetInt64() == done && report.GetProperty("ProcessId").GetInt32() == pid &&
                 report.GetProperty("StageRequestedUpdates").GetInt64() == count, "Broken predecessor or trainer PID.");
            position = CheckpointVerifier.Verify(stage, plan, profile, sha, deadline.Token, predecessor: position);
            done = position.Updates;
            ledger.WriteLine($"{DateTime.UtcNow:O}\t{done}\t{stage}\t{sha}\t{report.GetProperty("CursorReceiptSha256").GetString()}");
            Console.WriteLine($"verified={done}/{total} records={CheckpointVerifier.Records(done, TrainRecords, batch)}/{TrainRecords} stage={stage} report={sha} seconds_left={Remaining}");
            previous = stage;
            bool evaluated = false;
            if (done < total && Remaining > 1800 && !Path.Exists(cancel) && !Path.Exists(stop))
            {
                Evaluate(stage, position, report, version);
                evaluated = true;
            }
            // Only this series owns these stages. Never retire the external seed.
            // With serial execution, an unevaluated stage cannot replace or retire
            // the most recent independently evaluated rollback point.
            bool serial = position.Serial != null;
            if (!serial || evaluated) keep.Enqueue((stage, sha));
            if (CanRetire(serial, evaluated, keep.Count) && RetirementWindow())
            {
                var prior = keep.Peek();
                var result = CheckpointVerifier.Verify(prior.Stage, plan, profile, prior.Report, deadline.Token,
                    prune: true, allowSerialRetirement: serial ? RetirementWindow : null);
                if (result.Retired)
                {
                    keep.Dequeue();
                    Console.WriteLine($"retired={prior.Stage} report={prior.Report}");
                }
                else Console.WriteLine($"retirement_skipped={prior.Stage} controls_or_deadline_changed=true");
            }
        }
        if (done == total && Remaining > 1500 && !Path.Exists(stop) && !Path.Exists(cancel))
        {
            var package = Path.Combine(previous, "corpus-package.json");
            Execute(Math.Min(21600, Remaining - 600), "validate-corpus", "--plan", plan, "--package", previous,
                "--package-sha", Hash(package), "--output", Path.Combine(series, "validation.json"));
            Console.WriteLine($"validated={done} quality_accepted=false calibrated=false");
        }
        else Console.WriteLine($"saved={done}/{total} stopped={Path.Exists(stop)} cancelled={Path.Exists(cancel)} validation=NOT_RUN");
        return 0;
    }

    public void Dispose() { http.Dispose(); deadline.Dispose(); }
}
