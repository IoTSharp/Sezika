using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Runs without network access. The HTTP process can only read the published aggregate.
internal sealed class Collector(string root, string destination) : BackgroundService
{
    private const string PlanSha = "5825ac4360207ff5eb7a21211e6dfeee5b19942b55acede72a63721d72719913";
    private const int Limit = 1024 * 1024;

    private static string Read(string path, bool tail, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var size = f.Length;
        if (!tail && size > Limit) throw new InvalidDataException("Ledger bound.");
        var start = Math.Max(0, size - Limit);
        f.Position = start;
        var bytes = new byte[checked((int)(size - start))];
        f.ReadExactly(bytes);
        int offset = start == 0 ? 0 : Array.IndexOf(bytes, (byte)'\n') + 1;
        if (start != 0 && offset == 0) throw new InvalidDataException("Record bound.");
        return Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
    }

    private static TrainingStatus Capture(string directory, CancellationToken token, DateTimeOffset? at = null)
    {
        using var file = File.OpenRead(Path.Combine(directory, "plan.json"));
        if (file.Length is <= 0 or > 65536 || Convert.ToHexStringLower(SHA256.HashData(file)) != PlanSha)
            throw new InvalidDataException("Plan mismatch.");
        string path = Path.Combine(directory, "full.log");
        var touched = at ?? new DateTimeOffset(File.GetLastWriteTimeUtc(path));
        var log = Read(path, true, token);
        var ledger = Read(Path.Combine(directory, "full", "verified.tsv"), false, token);
        var snapshot = Progress.Parse(log, ledger, touched, at ?? DateTimeOffset.UtcNow, token);
        if (snapshot.State == "unavailable") throw new InvalidDataException("Progress mismatch.");
        Quality? quality = null;
        try { quality = Development.Latest(directory, log, ledger, token); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { Console.Error.WriteLine($"Development unreadable: {e.GetType().Name}"); }
        if (quality?.Step > snapshot.Verified) quality = null;
        return TrainingStatus.Create(snapshot, quality);
    }

    internal static void Check(string directory, CancellationToken token)
    {
        var time = DateTimeOffset.Parse("2026-12-18T09:50:19Z", System.Globalization.CultureInfo.InvariantCulture);
        var data = Capture(directory, token, time);
        if (data is not { State: "training", Updates: 4420, Records: 35360, Saved: 4096, Verified: 4096,
            StageEnd: 20480, Attempt: 2, Development.Step: 4096, HealthMs: 91, FreeGiB: 81 } ||
            data.Fresh(time.AddMinutes(2)) is not { State: "stale", Rate: null, HealthMs: null })
            throw new InvalidDataException("Frozen v5 sample mismatch.");
        Development.Check(directory, Read(Path.Combine(directory, "full.log"), true, token),
            Read(Path.Combine(directory, "full", "verified.tsv"), false, token), token);
        var json = JsonSerializer.Serialize(data, MonitorJson.Default.TrainingStatus);
        var html = Board.Render(data, null, 60);
        if (json.Length > 65536 || json.Contains("/root/") || html.Contains("/root/") ||
            !html.Contains("35,360") || !html.Contains("4,420"))
            throw new InvalidDataException("Invalid render.");
        Console.WriteLine($"PASS stage={data.Attempt}, updates={data.Updates}, rows={data.Records}, verified={data.Verified}, rate={data.Rate:F3}");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var clock = Stopwatch.StartNew();
        string pending = destination + ".new";
        for (int i = 0; i < 648_000 && clock.Elapsed < TimeSpan.FromDays(75); i++)
        {
            stoppingToken.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var data = Capture(root, deadline.Token);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(data, MonitorJson.Default.TrainingStatus);
                if (bytes.Length > 65536) throw new InvalidDataException("Status bound.");
                await File.WriteAllBytesAsync(pending, bytes, deadline.Token);
                File.Move(pending, destination, true);
                if (i % 30 == 0) Console.WriteLine($"sample={i} state={data.State} step={data.Updates} verified={data.Verified}");
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested &&
                e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
            {
                if (i % 6 == 0) Console.Error.WriteLine($"Sample unavailable: {e.GetType().Name}");
            }
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
    }
}
