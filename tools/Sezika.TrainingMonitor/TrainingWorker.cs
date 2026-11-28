using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

internal sealed partial class TrainingWorker(string root, string statusPath, string adoptedStage, string predecessorReceipt)
{
    private const int Goal = 4096;
    private const int Global = 14_592_720;
    private const int Attempts = 8;
    private const string Translation = "da214fdd10e65e4800fd8ac02b66ec21f19ab56541f4c2e7f18e63a6a80d3011";
    private const string Asr = "74301ee0b2cf9e39d0901bbc7b4e4e9f641d0668a31d67ae920c35f9d1ad62d5";

    private readonly string tooling = Path.Combine(root, "tooling-v5", "Sezika.Tooling");
    private readonly string adoptedTask = Path.Combine(root, "task-" + adoptedStage);
    private readonly string adoptedUnit = "sezika-fuhai-20261127-" + adoptedStage + ".service";
    private int attempt;
    private long saved;
    private TrainingPoint[] recent = [];
    private string state = "preparing";
    private string services = "paused";
    private ServiceReadback? readback;
    private JsonObject template = null!;
    private string? currentTask;
    private bool restoreAllowed;

    internal async Task<int> RunAsync(CancellationToken shutdown)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        deadline.CancelAfter(TimeSpan.FromMinutes(85));
        var token = deadline.Token;
        using var guard = new FileStream(Path.Combine(root, "continuation.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            template = ReadObject(Path.Combine(root, "resident-" + adoptedStage + "-request.json"));
            var prepared = ReadObject(Path.Combine(root, "task-prepare-stage1.json"));
            var verified = template["ResumeIdentity"]?.DeepClone().AsObject() ??
                throw new InvalidDataException("The admitted predecessor is missing.");
            var existing = ReadObject(predecessorReceipt);
            if (existing["Status"]?.GetValue<string>() != "PASS_four_file_sha_cursor_only")
                throw new InvalidDataException("The initial checkpoint receipt did not pass.");
            saved = existing["CompletedUpdates"]!.GetValue<long>();

            // The original unit started before the coordinator was installed.
            currentTask = adoptedTask;
            restoreAllowed = true;
            state = "training";
            for (var observation = 0; observation < 1200; observation++)
            {
                token.ThrowIfCancellationRequested();
                Observe(currentTask);
                Publish();
                if (!await UnitActive(adoptedUnit, token))
                    break;
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
            if (await UnitActive(adoptedUnit, token))
                throw new TimeoutException("Adopted unit exceeded observation bound.");
            verified = await VerifyLatest(currentTask, verified, token);

            var unchangedAttempts = 0;
            var initialSaved = saved;
            for (attempt = 1; attempt <= Attempts && saved < Goal; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var stage = Path.Combine(root, "continuation-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stage);
                currentTask = Path.Combine(stage, "task");
                state = "resuming";
                recent = [];
                Publish();

                var prepare = prepared.DeepClone().AsObject();
                prepare["OutputDirectory"] = currentTask;
                var prepareReceipt = await RunTool("task", "prepare", stage, prepare, 30, token);
                if (prepareReceipt != 0)
                    throw new InvalidOperationException("Task preparation failed.");

                var request = template.DeepClone().AsObject();
                request["TaskDirectory"] = currentTask;
                request["ResumeDirectory"] = verified["Directory"]!.GetValue<string>();
                request["ResumeIdentity"] = verified.DeepClone();
                request["StageUpdates"] = Goal - saved;
                var requestPath = Path.Combine(stage, "resident-request.json");
                WriteObject(requestPath, request);
                await RunResident(stage, requestPath, token);
                verified = await VerifyLatest(currentTask, verified, token);
                unchangedAttempts = saved == initialSaved ? unchangedAttempts + 1 : 0;
                initialSaved = saved;
                if (unchangedAttempts >= 2)
                    break;
            }
            state = saved == Goal ? "complete" : "partial";
            return saved == Goal ? 0 : 2;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
            OperationCanceledException or TimeoutException or JsonException)
        {
            Console.Error.WriteLine(error);
            state = "partial";
            return 2;
        }
        finally
        {
            if (restoreAllowed)
            {
                await Restore();
                Publish();
            }
        }
    }

    private async Task RunResident(string stage, string request, CancellationToken token)
    {
        using var child = Start(tooling, "task", "resident", "--request", request, "--output",
            Path.Combine(stage, "resident-result.json"), "--timeout-seconds", "5700");
        try
        {
            state = "training";
            var exit = child.WaitForExitAsync(token);
            for (var observation = 0; observation < 1150 && !exit.IsCompleted; observation++)
            {
                Observe(currentTask!);
                Publish();
                await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(5), token));
                token.ThrowIfCancellationRequested();
            }
            if (!exit.IsCompleted)
                throw new TimeoutException("Resident process exceeded observation bound.");
            await exit;
            Console.WriteLine($"Resident exit {child.ExitCode}.");
        }
        finally
        {
            if (!child.HasExited)
            {
                RequestStop(currentTask!);
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(80));
                try { await child.WaitForExitAsync(grace.Token); }
                catch (OperationCanceledException)
                {
                    child.Kill(entireProcessTree: true);
                    using var reap = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await child.WaitForExitAsync(reap.Token);
                }
            }
        }
    }

    private async Task<JsonObject> VerifyLatest(string task, JsonObject predecessor, CancellationToken token)
    {
        var training = GetTraining(task);
        if (training is null || !Directory.Exists(training))
            return predecessor;
        var candidates = ReadCheckpoints(training).OrderByDescending(x => x.Step).ToArray();
        foreach (var (directory, step) in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (step <= saved)
                break;
            var request = predecessor.DeepClone().AsObject();
            request["Directory"] = directory;
            request["CheckpointSha256"] = Digest(Path.Combine(directory, "checkpoint.json"));
            request["CursorSha256"] = Digest(Path.Combine(directory, "corpus-cursor.json"));
            var stage = Path.Combine(root, "verification-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            var code = await RunTool("checkpoint", "verify", stage, request, 90, token);
            if (code != 0)
                continue;
            var receipt = ReadObject(Path.Combine(stage, "verify-result.json"));
            if (receipt["Status"]?.GetValue<string>() != "PASS_four_file_sha_cursor_only" ||
                receipt["CompletedUpdates"]!.GetValue<long>() != step)
                throw new InvalidDataException("Checkpoint verification and directory position differ.");
            saved = step;
            Publish();
            return request;
        }
        return predecessor;
    }

    private void Observe(string task)
    {
        var training = GetTraining(task);
        if (training is null)
            return;
        try
        {
            var log = Path.Combine(Path.GetDirectoryName(training)!, "execution", "stdout.bin");
            using var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var size = file.Length;
            file.Position = Math.Max(0, size - 32768);
            var bytes = new byte[Math.Min(size, 32768)];
            file.ReadExactly(bytes);
            var matches = UpdatePattern().Matches(Encoding.UTF8.GetString(bytes));
            var points = matches.TakeLast(48).Select(match => new TrainingPoint(
                long.Parse(match.Groups["step"].Value, CultureInfo.InvariantCulture),
                double.Parse(match.Groups["loss"].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups["tokens"].Value, CultureInfo.InvariantCulture),
                double.Parse(match.Groups["elapsed"].Value, CultureInfo.InvariantCulture))).ToArray();
            if (points.Length > 0)
                recent = points;
        }
        catch (IOException) { }
    }

    private void Publish()
    {
        var point = recent.LastOrDefault();
        var training = currentTask is null ? null : GetTraining(currentTask);
        var onDisk = training is null ? 0 : ReadCheckpoints(training).Select(x => x.Step).DefaultIfEmpty().Max();
        var update = new TrainingStatus(state, DateTimeOffset.UtcNow, Math.Max(Math.Max(saved, onDisk), point?.Update ?? 0),
            Math.Max(saved, onDisk), Goal, Global, Math.Min(attempt, Attempts),
            point?.Loss, point?.Tokens, point?.ElapsedSeconds, recent, services, readback);
        var pending = statusPath + ".pending";
        File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(update, MonitorJson.Default.TrainingStatus));
        File.Move(pending, statusPath, overwrite: true);
    }

    private static string? GetTraining(string task)
    {
        if (!Directory.Exists(task))
            return null;
        var runs = Directory.EnumerateDirectories(task, "resident-*").Take(2).ToArray();
        return runs.Length == 1 ? Path.Combine(runs[0], "training") : null;
    }

    private static IEnumerable<(string Directory, long Step)> ReadCheckpoints(string training)
    {
        if (!Directory.Exists(training))
            yield break;
        foreach (var directory in Directory.EnumerateDirectories(training, "checkpoint-*").Take(4))
        {
            var name = Path.GetFileName(directory);
            if (long.TryParse(name.AsSpan("checkpoint-".Length), out var step) && step > 0 && step <= Goal &&
                File.Exists(Path.Combine(directory, "checkpoint.json")) &&
                File.Exists(Path.Combine(directory, "corpus-cursor.json")) &&
                File.Exists(Path.Combine(directory, "weights.safetensors")) &&
                File.Exists(Path.Combine(directory, "moments.safetensors")))
                yield return (directory, step);
        }
    }

    private async Task Restore()
    {
        services = "restoring";
        Publish();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var token = budget.Token;
        try
        {
            if (await UnitActive(adoptedUnit, token))
            {
                RequestStop(adoptedTask);
                for (var observation = 0; observation < 16 && await UnitActive(adoptedUnit, token); observation++)
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
            var gpu = await Capture("/usr/bin/nvidia-smi", token,
                "--query-compute-apps=pid", "--format=csv,noheader");
            if (gpu.Code != 0 || !string.IsNullOrWhiteSpace(gpu.Output))
                throw new InvalidOperationException("GPU still has a compute process. Service restoration requires readback.");
            using var startTomur = Start("/usr/bin/systemctl", "start", "--no-block", "tomur.service");
            using var startContainers = Start("/usr/bin/docker", "start", Translation, Asr);
            await Task.WhenAll(startTomur.WaitForExitAsync(token), startContainers.WaitForExitAsync(token));

            for (var observation = 0; observation < 18; observation++)
            {
                readback = new(
                    await HttpStatus("http://127.0.0.1:5237/health", token),
                    await HttpStatus("http://127.0.0.1:5137/api/runtime/status", token),
                    await HttpStatus("http://127.0.0.1:8003/health", token),
                    await HttpStatus("http://127.0.0.1:8001/health", token));
                var translation = await ContainerState(Translation, token);
                var asr = await ContainerState(Asr, token);
                if (await UnitActive("digisyn-hearon.service", token) && await UnitActive("tomur.service", token) &&
                    translation && asr)
                {
                    services = readback is { Hearon: "200", Tomur: "200", Translation: "200", Asr: "200" } ?
                        "restored" : "started";
                    if (services == "restored" || observation >= 7)
                        return;
                }
                Publish();
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        {
            Console.Error.WriteLine(error);
        }
        if (services != "started")
            services = "needs_readback";
    }

    private static void RequestStop(string task)
    {
        var marker = Path.Combine(task, "STOP");
        if (Directory.Exists(task) && !File.Exists(marker))
            File.WriteAllText(marker, "coordinator safe stop\n");
    }

    private async Task<int> RunTool(string group, string action, string stage, JsonObject request, int seconds,
        CancellationToken token)
    {
        var requestPath = Path.Combine(stage, action + "-request.json");
        WriteObject(requestPath, request);
        using var child = Start(tooling, group, action, "--request", requestPath, "--output",
            Path.Combine(stage, action + "-result.json"), "--timeout-seconds", seconds.ToString(CultureInfo.InvariantCulture));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds + 10));
        try { await child.WaitForExitAsync(limit.Token); return child.ExitCode; }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
    }

    private static async Task<bool> UnitActive(string unit, CancellationToken token)
    {
        var state = await Capture("/usr/bin/systemctl", token, "show", "-p", "ActiveState", "--value", unit);
        if (state.Code != 0 && state.Output.Length == 0)
            return false;
        return state.Output.Trim() is "active" or "activating" or "deactivating";
    }

    private static async Task<bool> ContainerState(string id, CancellationToken token)
    {
        var state = await Capture("/usr/bin/docker", token, "inspect", "--format", "{{.State.Running}}", id);
        return state.Code == 0 && state.Output.Trim() == "true";
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private static async Task<string> HttpStatus(string url, CancellationToken token)
    {
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            return ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { return "UNKNOWN"; }
    }

    private static async Task<(int Code, string Output)> Capture(string executable, CancellationToken token, params string[] args)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        var info = StartInfo(executable, args);
        info.RedirectStandardOutput = true;
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start status probe.");
        try
        {
            var read = process.StandardOutput.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            return (process.ExitCode, await read);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    private static Process Start(string executable, params string[] args)
    {
        var process = Process.Start(StartInfo(executable, args)) ??
            throw new InvalidOperationException("Unable to start owned process.");
        Console.WriteLine($"pid={process.Id} parent={Environment.ProcessId} utc={DateTimeOffset.UtcNow:O} {executable} {string.Join(' ', args)}");
        return process;
    }

    private static ProcessStartInfo StartInfo(string executable, string[] args)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        return info;
    }

    private static string Digest(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 65536)
            throw new InvalidDataException("Checkpoint metadata size exceeded.");
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    private static JsonObject ReadObject(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 65536)
            throw new InvalidDataException("Receipt size exceeded.");
        return JsonNode.Parse(file)?.AsObject() ?? throw new InvalidDataException("Receipt is empty.");
    }

    private static void WriteObject(string path, JsonObject value)
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        using var writer = new Utf8JsonWriter(file);
        value.WriteTo(writer);
    }

    [GeneratedRegex(@"^train-corpus updates=(?<step>\d+)/14592720,phase_end=\d+,epoch=\d+,tokens=(?<tokens>\d+),loss=(?<loss>[\d.Ee+\-]+),elapsed=(?<elapsed>[\d.]+)s\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant, 100)]
    private static partial Regex UpdatePattern();
}
