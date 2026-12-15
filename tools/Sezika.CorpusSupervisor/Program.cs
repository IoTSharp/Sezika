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
        Console.WriteLine($"verified={CheckpointVerifier.Verify(stage, plan, profile, reportSha, CancellationToken.None)}");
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
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 65536 };
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly string root, plan, profile, trainer, seed, reportHash, series, stop, cancel;
    private readonly string planHash, profileHash, auditHash;
    private readonly int seconds, stages, size;
    private readonly CancellationTokenSource deadline;
    private const long Total = 14_592_720;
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
        for (int i = 0; i < 2; i++)
        {
            timer.Token.ThrowIfCancellationRequested();
            Need(Bound(Total - 2 + i, 4) == 2 - i, "Final stage exceeded denominator.");
        }
        Need(Bound(256, 1) == 1 && Bound(Total, 8) == 0 && Unhealthy(3, 90) &&
            Unhealthy(0, 31) && !Unhealthy(2, 40), "Safety boundaries differ.");
        Console.WriteLine("PASS arithmetic and guard checks only");
    }

    private static int Bound(long done, int width) => checked((int)Math.Min(Total - done, width));
    private static bool Unhealthy(int consecutive, long freeGiB) => consecutive >= 3 || freeGiB < 32;
    private static void Need(bool valid, string message) { if (!valid) throw new InvalidDataException(message); }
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

    private void Inputs()
    {
        var audit = Path.Combine(root, "unicode.json");
        Need(Hash(plan) == planHash && Hash(profile) == profileHash && Hash(audit) == auditHash, "Inputs changed.");
        var p = Read(plan);
        var a = Read(audit);
        var pr = Read(profile);
        Need(p.GetProperty("Epochs").GetInt32() == 1 && p.GetProperty("TrainRecords").GetInt64() == Total &&
             p.GetProperty("MaximumOwnedBytes").GetInt64() <= 14 * GiB &&
             p.GetProperty("MaximumTokens").GetInt32() == 8192 &&
             p.GetProperty("TrainerSha256").GetString() == Hash(trainer) &&
             a.GetProperty("CompleteUnicodeScan").GetBoolean() && a.GetProperty("Train").GetInt64() == Total &&
             a.GetProperty("ShardEofs").GetInt32() == 353 && a.GetProperty("Development").GetInt32() == 1619168 &&
             a.GetProperty("Family").GetProperty("SplitOverlap").GetInt64() == 0 &&
             a.GetProperty("OriginalTokenSequence").GetProperty("SplitOverlap").GetInt64() == 0 &&
             a.GetProperty("LongestTokens").GetInt32() <= 8192 &&
             a.GetProperty("TokenizerSha256").GetString() == pr.GetProperty("Inputs").GetProperty("TokenizerSha256").GetString(),
             "Complete private training admission differs.");
        foreach (var field in new[] { "SequenceEncoding", "CorpusManifestSha256", "CorpusBindingsSha256", "LengthReportSha256", "MaximumTokens" })
            Need(JsonElement.DeepEquals(p.GetProperty(field), a.GetProperty(field)), $"Audit field {field} differs.");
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

    private void Evaluate(string stage, long done, JsonElement report)
    {
        var baselinePath = Path.Combine(root, "clean-v4.json");
        Need(Hash(baselinePath) == Environment.GetEnvironmentVariable("SEZIKA_BASELINE_SHA256"), "Baseline digest differs.");
        var baseline = Read(baselinePath);
        Need(Hash(Path.Combine(root, "Clean")) == baseline.GetProperty("EvaluatorSha256").GetString() &&
             baseline.GetProperty("UnicodeAuditSha256").GetString() == auditHash &&
             baseline.GetProperty("Inputs").GetProperty("PlanSha256").GetString() == planHash,
             "Clean evaluator or baseline identity differs.");
        var dest = Path.Combine(stage, "development.json");
        var cursor = report.GetProperty("CursorReceiptSha256").GetString()!;
        var pid = Execute(1200, "evaluate", plan, planHash, trainer, Path.Combine(stage, $"checkpoint-{done:D10}"),
                          cursor, Path.Combine(root, "unicode.json"), auditHash, dest);
        var dev = Read(dest);
        var ce = dev.GetProperty("SourceMacroCrossEntropy").GetDouble();
        Need(dev.GetProperty("SampleSha256").GetString() == baseline.GetProperty("SampleSha256").GetString() &&
             dev.GetProperty("CursorSha256").GetString() == cursor && dev.GetProperty("ProcessId").GetInt32() == pid &&
             dev.GetProperty("Updates").GetInt64() == done && dev.GetProperty("AdaptationUpdates").GetInt32() == 0 &&
             dev.GetProperty("SampleRows").GetInt32() == 544 && double.IsFinite(ce) && ce >= 0,
             "Independent development evaluation differs.");
        Console.WriteLine($"development={done} source_macro_ce={ce:R} sha={Hash(dest)}");
    }

    internal int Run()
    {
        using var mutex = new FileStream(Path.Combine(root, "supervisor.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Need(!Path.Exists(series) && !Path.Exists(cancel) && !Path.Exists(stop), "Existing series or control marker.");
        Inputs();
        var done = CheckpointVerifier.Verify(seed, plan, profile, reportHash, deadline.Token);
        var previous = seed;
        Directory.CreateDirectory(series);
        using var ledger = new StreamWriter(new FileStream(Path.Combine(series, "verified.tsv"), FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        var keep = new Queue<(string Stage, string Report)>();
        for (int index = 1; index <= stages && done < Total && Remaining >= 1500; index++)
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(86400, Remaining)));
            if (Path.Exists(stop) || Path.Exists(cancel)) break;
            Inputs();
            string stage = Path.Combine(series, $"stage-{index:D4}");
            int count = Bound(done, size);
            if (size >= 4096 && done < 4096) count = (int)(4096 - done);
            var checkpoint = Path.Combine(previous, $"checkpoint-{done:D10}");
            var pid = Execute(Math.Min(21600, Remaining - 600), "train-corpus", "--plan", plan, "--profile", profile,
                "--resume", checkpoint, "--stage-updates", count.ToString(), "--stop-file", stop, "--output", stage);
            var path = Path.Combine(stage, "training-report.json");
            string sha = Hash(path);
            var report = Read(path);
            Need(report.GetProperty("InitialUpdates").GetInt64() == done && report.GetProperty("ProcessId").GetInt32() == pid &&
                 report.GetProperty("StageRequestedUpdates").GetInt64() == count, "Broken predecessor or trainer PID.");
            done = CheckpointVerifier.Verify(stage, plan, profile, sha, deadline.Token);
            ledger.WriteLine($"{DateTime.UtcNow:O}\t{done}\t{stage}\t{sha}\t{report.GetProperty("CursorReceiptSha256").GetString()}");
            Console.WriteLine($"verified={done}/{Total} stage={stage} report={sha} seconds_left={Remaining}");
            previous = stage;
            keep.Enqueue((stage, sha));
            if (done < Total && Remaining > 1800 && !Path.Exists(cancel) && !Path.Exists(stop))
                Evaluate(stage, done, report);
            if (keep.Count > 2 && Remaining > 1200 && !Path.Exists(cancel) && !Path.Exists(stop))
            {
                var retired = keep.Dequeue();
                CheckpointVerifier.Verify(retired.Stage, plan, profile, retired.Report, deadline.Token, true);
                Console.WriteLine($"retired={retired.Stage} report={retired.Report}");
            }
        }
        if (done == Total && Remaining > 1500 && !Path.Exists(stop) && !Path.Exists(cancel))
        {
            var package = Path.Combine(previous, "corpus-package.json");
            Execute(Math.Min(21600, Remaining - 600), "validate-corpus", "--plan", plan, "--package", previous,
                "--package-sha", Hash(package), "--output", Path.Combine(series, "validation.json"));
            Console.WriteLine($"validated={done} quality_accepted=false calibrated=false");
        }
        else Console.WriteLine($"saved={done}/{Total} stopped={Path.Exists(stop)} cancelled={Path.Exists(cancel)} validation=NOT_RUN");
        return 0;
    }

    public void Dispose() { http.Dispose(); deadline.Dispose(); }
}
