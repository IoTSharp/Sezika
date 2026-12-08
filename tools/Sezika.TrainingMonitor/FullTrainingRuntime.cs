using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

internal sealed partial class FullTrainingWorker
{
    private sealed class TransientGpuProbeException(string message) : Exception(message);
    private const string TomurUnit = "tomur.service";
    private const string Translation = "da214fdd10e65e4800fd8ac02b66ec21f19ab56541f4c2e7f18e63a6a80d3011";
    private const string Asr = "74301ee0b2cf9e39d0901bbc7b4e4e9f641d0668a31d67ae920c35f9d1ad62d5";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private static readonly string[] CheckpointNames =
        ["weights.safetensors", "moments.safetensors", "checkpoint.json", "corpus-cursor.json", "corpus-cursor.pending"];

    private void CleanRetired(CancellationToken token)
    {
        if (journal.Retired is not { } retired)
            return;
        var task = ValidateTask(retired.Task);
        var training = TrainingDirectory(task);
        if (training is not null)
        {
            RequireTaskMarker(task);
            foreach (var checkpoint in Checkpoints(training))
            {
                token.ThrowIfCancellationRequested();
                Reclaim(checkpoint.Directory);
            }
        }
        if (retired.Obsolete is { } obsolete && obsolete.Directory != seed.Directory)
        {
            var oldTask = ValidateTask(Path.GetFullPath(Path.Combine(obsolete.Directory, "../../..")));
            RequireTaskMarker(oldTask);
            Reclaim(obsolete.Directory);
        }
        journal = journal with { Retired = null };
        Persist();
    }

    private void Reclaim(string directory)
    {
        if (directory == seed.Directory || directory == journal.Latest.Directory ||
            directory == journal.Previous?.Directory || !Directory.Exists(directory))
            return;
        var owned = RequireExactPath(directory);
        var entries = Directory.EnumerateFileSystemEntries(owned).Take(CheckpointNames.Length + 1).ToArray();
        if (entries.Length > CheckpointNames.Length ||
            entries.Any(entry => !CheckpointNames.Contains(Path.GetFileName(entry), StringComparer.Ordinal)))
            throw new IOException("Unexpected entries in a retired checkpoint directory. Evidence preserved.");
        foreach (var entry in entries)
        {
            var file = new FileInfo(RequireExactPath(entry));
            if (!file.Exists)
                throw new IOException("Checkpoint entry is not a regular file.");
            if (file.Name is "weights.safetensors" or "moments.safetensors")
                File.Delete(file.FullName);
        }
        Console.WriteLine($"Retired checkpoint tensor payloads: {owned}");
    }

    private void RequireTaskMarker(string task)
    {
        var path = RequireExactPath(Path.Combine(task, "OWNED_BY_SEZIKA_REPOSITORY_TASK"));
        using var file = File.OpenRead(path);
        if (file.Length > 256)
            throw new IOException("Unexpected task owner marker.");
        using var reader = new StreamReader(file);
        if (reader.ReadToEnd().Trim() != runId)
            throw new IOException("Retired checkpoint is outside this run's ownership.");
    }

    private static bool HasFourFiles(string directory) =>
        File.Exists(Path.Combine(directory, "checkpoint.json")) && File.Exists(Path.Combine(directory, "corpus-cursor.json")) &&
        File.Exists(Path.Combine(directory, "weights.safetensors")) && File.Exists(Path.Combine(directory, "moments.safetensors"));

    private static (string Directory, long Step)[] Checkpoints(string training)
    {
        if (!Directory.Exists(training))
            return [];
        var directories = Directory.EnumerateDirectories(training, "checkpoint-*").Take(4).ToArray();
        if (directories.Length > 3)
            throw new IOException("Unexpected checkpoint directory count.");
        var checkpoints = new (string, long)[directories.Length];
        for (var i = 0; i < directories.Length; i++)
        {
            var name = Path.GetFileName(directories[i]);
            if (name.Length != 21 || !long.TryParse(name.AsSpan(11), NumberStyles.None, CultureInfo.InvariantCulture, out var step))
                throw new IOException("Unexpected checkpoint directory name.");
            checkpoints[i] = (directories[i], step);
        }
        return checkpoints;
    }

    private string? TrainingDirectory(string task)
    {
        ValidateTask(task);
        if (!Directory.Exists(task))
            return null;
        var runs = Directory.EnumerateDirectories(task, "resident-*").Take(2).ToArray();
        if (runs.Length == 0)
            return null;
        if (runs.Length != 1 || !Guid.TryParseExact(Path.GetFileName(runs[0]).AsSpan(9), "N", out _))
            throw new IOException("Unexpected resident stage directory.");
        return RequireExactPath(Path.Combine(runs[0], "training"));
    }

    private string ValidateTask(string path)
    {
        var full = RequireExactPath(path);
        var relative = Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar);
        var bridge = relative is [var bridgeName] && bridgeName.EndsWith("-task", StringComparison.Ordinal);
        var worker = relative is [var stage, "task"] && StageName().IsMatch(stage);
        if ((!bridge && !worker) || relative[0] is "." or "..")
            throw new IOException("Task directory is outside this continuation's owned paths.");
        return full;
    }

    private void ValidateCheckpointPath(string path)
    {
        var full = RequireExactPath(path);
        if (full == seed.Directory)
            return;
        var name = Path.GetFileName(full);
        if (name.Length != 21 || !name.StartsWith("checkpoint-", StringComparison.Ordinal) ||
            !long.TryParse(name.AsSpan(11), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new IOException("Unexpected checkpoint identity.");
        var task = ValidateTask(Path.GetFullPath(Path.Combine(full, "../../..")));
        if (TrainingDirectory(task) != Path.GetDirectoryName(full))
            throw new IOException("Checkpoint ancestry differs from the owned resident stage.");
        RequireTaskMarker(task);
    }

    private static string RequireExactPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full != path)
            throw new IOException("Non-canonical run path.");
        string? candidate = full;
        for (var depth = 0; depth < 64 && candidate is not null; depth++)
        {
            if (Path.Exists(candidate) && (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked path is outside the owned scope.");
            candidate = Path.GetDirectoryName(candidate);
        }
        if (candidate is not null)
            throw new IOException("Run path depth exceeds the limit.");
        return full;
    }

    private string EvidenceDirectory(string prefix)
    {
        var path = Path.Combine(root, prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static int Option(string name, int fallback, int low, int high)
    {
        var raw = Environment.GetEnvironmentVariable("SEZIKA_FULL_" + name);
        var value = raw is null ? fallback : int.Parse(raw, NumberStyles.None, CultureInfo.InvariantCulture);
        return value < low || value > high ? throw new InvalidDataException($"Full training option {name} outside [{low},{high}].") : value;
    }

    private async Task PauseGpuServices(CancellationToken token)
    {
        var known = await KnownGpuServicePids(token);
        await RequireIdleGpu(token, known);
        serviceState = "paused";
        Publish();
        if (!await UnitActive(TomurUnit, token) && known.Count == 0)
            return;
        if (await RunNative("/usr/bin/systemctl", TimeSpan.FromSeconds(120), token, "stop", TomurUnit) != 0 ||
            await RunNative("/usr/bin/docker", TimeSpan.FromSeconds(80), token,
                "stop", "--time", "30", Translation, Asr) != 0)
            throw new InvalidOperationException("Could not stop the explicitly managed GPU services.");
        await RequireIdleGpu(token);
    }

    private async Task<HashSet<int>> KnownGpuServicePids(CancellationToken token)
    {
        var tomur = await Capture("/usr/bin/systemctl", token, "show", "-p", "MainPID", "--value", TomurUnit);
        var containers = await Capture("/usr/bin/docker", token, "inspect", "--format", "{{.State.Pid}}", Translation, Asr);
        if (tomur.Code != 0 || containers.Code != 0)
            throw new TransientGpuProbeException("Could not identify the explicitly managed GPU services.");
        var roots = (tomur.Output + "\n" + containers.Output).Split('\n',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Take(4)
            .Select(pid => int.Parse(pid, CultureInfo.InvariantCulture)).Where(pid => pid > 0).ToHashSet();
        var gpu = await ComputePids(token);
        var known = new HashSet<int>(roots);
        foreach (var pid in gpu)
        {
            var candidate = pid;
            for (var depth = 0; depth < 24 && candidate > 1; depth++)
            {
                token.ThrowIfCancellationRequested();
                if (roots.Contains(candidate))
                {
                    known.Add(pid);
                    break;
                }
                var status = File.ReadLines($"/proc/{candidate}/status").Take(12)
                    .FirstOrDefault(line => line.StartsWith("PPid:", StringComparison.Ordinal));
                candidate = status is null ? 0 : int.Parse(status.AsSpan(5), CultureInfo.InvariantCulture);
            }
        }
        return known;
    }

    private async Task RequireIdleGpu(CancellationToken token, HashSet<int>? allowed = null)
    {
        var processes = await ComputePids(token);
        if (processes.Any(pid => !(allowed?.Contains(pid) ?? false)))
            throw new InvalidOperationException("Pinned GPU has an unrelated compute process.");
    }

    private async Task<int[]> ComputePids(CancellationToken token)
    {
        var uuid = StringField(template, "GpuUuid");
        if (uuid.Length != 32 || !uuid.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Pinned GPU UUID differs.");
        uuid = uuid.ToLowerInvariant();
        var nvidiaId = $"GPU-{uuid[..8]}-{uuid[8..12]}-{uuid[12..16]}-{uuid[16..20]}-{uuid[20..]}";
        var gpu = await Capture(StringField(template, "NvidiaSmiExecutable"), token, "--id=" + nvidiaId,
            "--query-compute-apps=pid", "--format=csv,noheader,nounits");
        if (gpu.Code != 0)
            throw new TransientGpuProbeException("Pinned GPU observation failed.");
        var pids = gpu.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (pids.Length > 128)
            throw new InvalidDataException("GPU process observation exceeds its bound.");
        return pids.Select(pid => int.Parse(pid, CultureInfo.InvariantCulture)).ToArray();
    }

    private async Task RestoreGpuServices()
    {
        serviceState = "restoring";
        Publish();
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var token = budget.Token;
        try
        {
            if (journal.Pending is { SystemdUnit: not null } bridge && await UnitActive(bridge.SystemdUnit, token))
            {
                RequestStop(bridge.Task);
                for (var sample = 0; sample < 32 && await UnitActive(bridge.SystemdUnit, token); sample++)
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
            var known = await KnownGpuServicePids(token);
            await RequireIdleGpu(token, known);
            await RunNative("/usr/bin/systemctl", TimeSpan.FromSeconds(20), token, "start", "--no-block", TomurUnit);
            await RunNative("/usr/bin/docker", TimeSpan.FromSeconds(50), token, "start", Translation, Asr);
            for (var sample = 0; sample < 40; sample++)
            {
                var probes = await Task.WhenAll(Health("http://127.0.0.1:5237/health", token),
                    Health("http://127.0.0.1:5137/api/runtime/status", token), Health("http://127.0.0.1:8003/health", token),
                    Health("http://127.0.0.1:8001/health", token));
                serviceReadback = new(probes[0], probes[1], probes[2], probes[3]);
                if (probes.All(code => code == "200"))
                {
                    serviceState = "restored";
                    return;
                }
                serviceState = "started";
                Publish();
                await Task.Delay(TimeSpan.FromSeconds(7), token);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
            TransientGpuProbeException or TimeoutException or OperationCanceledException or FormatException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine(error);
            serviceState = "needs_readback";
        }
    }

    private static async Task<string> Health(string url, CancellationToken token)
    {
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            return ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException)
        {
            return "UNKNOWN";
        }
    }

    private async Task<(int Code, int Pid)> RunObserved(string executable, PendingTrainingStage? pending, TimeSpan duration,
        CancellationToken token, params string[] args)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(duration);
        using var child = Start(executable, args);
        try
        {
            displayState = pending is null ? "validating" : "training";
            var exit = child.WaitForExitAsync(limit.Token);
            var maximumSamples = checked((int)Math.Ceiling(duration.TotalSeconds / 5));
            for (var observation = 0; observation <= maximumSamples && !exit.IsCompleted; observation++)
            {
                if (File.Exists(stopPath))
                {
                    if (pending is null)
                        throw new OperationCanceledException("Full training stop requested.");
                    RequestStop(pending.Task);
                }
                if (pending is not null)
                    Observe(pending.Task);
                Publish();
                await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(5), limit.Token));
                limit.Token.ThrowIfCancellationRequested();
            }
            if (!exit.IsCompleted)
                throw new TimeoutException("Observed command exceeded its sample budget.");
            await exit;
            if (pending is not null)
                Observe(pending.Task);
            return (child.ExitCode, child.Id);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Observed command exceeded {duration.TotalSeconds:F0} seconds.");
        }
        finally
        {
            if (!child.HasExited && pending is not null)
            {
                RequestStop(pending.Task);
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(150));
                try { await child.WaitForExitAsync(grace.Token); }
                catch (OperationCanceledException) { await KillOwned(child); }
            }
            else
                await KillOwned(child);
        }
    }

    private async Task<int> RunTool(string group, string action, string stage, JsonObject request, int seconds,
        CancellationToken token)
    {
        var requestPath = Path.Combine(stage, action + "-request.json");
        WriteObject(requestPath, request);
        return await RunNative(Tooling, TimeSpan.FromSeconds(seconds + 10), token,
            group, action, "--request", requestPath, "--output", Path.Combine(stage, action + "-result.json"),
            "--timeout-seconds", seconds.ToString(CultureInfo.InvariantCulture));
    }

    private static async Task<bool> UnitActive(string unit, CancellationToken token)
    {
        var state = await Capture("/usr/bin/systemctl", token, "show", "-p", "ActiveState", "--value", unit);
        if (state.Code != 0 && state.Output.Length == 0)
            throw new IOException($"Could not verify systemd unit state: {unit}.");
        return state.Output.Trim() is "active" or "activating" or "deactivating" or "reloading";
    }

    private static async Task<int> RunNative(string executable, TimeSpan timeout, CancellationToken token,
        params string[] args)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        using var child = Start(executable, args);
        try
        {
            await child.WaitForExitAsync(limit.Token);
            return child.ExitCode;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Native process exceeded {timeout.TotalSeconds:F0} seconds.");
        }
        finally { await KillOwned(child); }
    }

    private static async Task<(int Code, string Output)> Capture(string executable, CancellationToken token,
        params string[] args)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        using var child = Start(executable, args, capture: true);
        try
        {
            var text = new char[16384];
            var count = await child.StandardOutput.ReadBlockAsync(text.AsMemory(), limit.Token);
            if (count == text.Length)
                throw new IOException("Native command output exceeded the buffer bound.");
            await child.WaitForExitAsync(limit.Token);
            return (child.ExitCode, new string(text, 0, count));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Process readback exceeded 12 seconds.");
        }
        finally { await KillOwned(child); }
    }

    private static Process Start(string executable, string[] args, bool capture = false)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = capture };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start owned process.");
        Console.WriteLine($"pid={process.Id} parent={Environment.ProcessId} launched={DateTimeOffset.UtcNow:O} " +
            JsonSerializer.Serialize(new[] { executable }.Concat(args).ToArray(), ContinuationJson.Default.StringArray));
        return process;
    }

    private static async Task KillOwned(Process child)
    {
        if (child.HasExited)
            return;
        try { child.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (child.HasExited) { }
        using var reap = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await child.WaitForExitAsync(reap.Token);
    }

    private static void RequestStop(string task)
    {
        if (!Directory.Exists(task))
            return;
        var marker = Path.Combine(task, "STOP");
        if (!File.Exists(marker))
            WriteNew(marker, "coordinator safe stop\n"u8);
    }

    private static string StringField(JsonObject value, string field) =>
        value[field]?.GetValue<string>() ?? throw new InvalidDataException($"Missing {field}.");

    private static string Digest(string path)
    {
        using var file = File.OpenRead(RequireExactPath(path));
        if (file.Length > 65536)
            throw new InvalidDataException("Pinned metadata exceeds 64 KiB.");
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    private static JsonObject ReadObject(string path, int limit = 65536)
    {
        using var file = File.OpenRead(RequireExactPath(path));
        if (file.Length > limit)
            throw new InvalidDataException("Metadata size exceeded.");
        return JsonNode.Parse(file)?.AsObject() ?? throw new InvalidDataException("Metadata is empty.");
    }

    private static T ReadJson<T>(string path, JsonTypeInfo<T> type)
    {
        using var file = File.OpenRead(RequireExactPath(path));
        if (file.Length > 65536)
            throw new InvalidDataException("Metadata size exceeded.");
        return JsonSerializer.Deserialize(file, type) ?? throw new InvalidDataException("Metadata is empty.");
    }

    private static void WriteObject(string path, JsonObject value)
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        using var writer = new Utf8JsonWriter(file);
        value.WriteTo(writer);
    }

    private static void WriteNew(string path, ReadOnlySpan<byte> bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    private static void AtomicWrite(string path, byte[] bytes, bool durable)
    {
        var pending = path + ".pending";
        using (var file = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: durable);
        }
        File.Move(pending, path, overwrite: true);
        if (durable && OperatingSystem.IsLinux())
        {
            var descriptor = OpenDirectory(Path.GetDirectoryName(path)!, 0x10000);
            if (descriptor < 0)
                throw new IOException("Unable to open directory for journal synchronization.");
            try
            {
                if (Synchronize(descriptor) != 0)
                    throw new IOException("Unable to synchronize continuation journal.");
            }
            finally { Close(descriptor); }
        }
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenDirectory(string path, int flags);
    [LibraryImport("libc", EntryPoint = "fsync")]
    private static partial int Synchronize(int descriptor);
    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);

    [GeneratedRegex(@"^stage-[0-9]{6,7}-[a-f0-9]{32}$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex StageName();
}
