using System.Globalization;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

internal sealed record NativeTrainingRequest(
    string Executable,
    string WorkingDirectory,
    string StatusFile,
    string[] Arguments,
    long StageEnd,
    long Global,
    int TimeoutSeconds,
    string? ExecutableSha256 = null);

internal static partial class NativeTrainingWorker
{
    private const int RecentLimit = 48;
    private const int MaximumArguments = 64;
    private const int MaximumArgumentBytes = 32 * 1024;
    private const int MaximumErrorBytes = 64 * 1024;
    private static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(10);

    internal static async Task<int> RunAsync(string requestPath, CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The Windows native worker requires Windows.");

        var request = ReadRequest(requestPath);
        ValidateRequest(request);
        var executableSha = await HashExecutableAsync(request.Executable, cancellation).ConfigureAwait(false);
        if (request.ExecutableSha256 is not null &&
            !string.Equals(request.ExecutableSha256, executableSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Native training executable SHA-256 differs from the pinned request.");

        var recent = new List<TrainingPoint>(RecentLimit);
        long updates = 0;
        long saved = 0;
        var state = "starting";
        var lastStatus = DateTimeOffset.MinValue;
        WriteStatus(request.StatusFile, state, updates, saved, request, null, recent);

        using var process = Start(request);
        state = "training";
        var errors = new BoundedText(MaximumErrorBytes);
        var stderr = DrainErrorAsync(process.StandardError, errors, cancellation);
        var timed = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timed.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
        var timedOut = false;
        var cancelled = false;
        try
        {
            await foreach (var line in ReadLines(process.StandardOutput, timed.Token).ConfigureAwait(false))
            {
                if (TryParseUpdate(line, out var point))
                {
                    updates = Math.Max(updates, point.Update);
                    AddRecent(recent, point);
                    if (DateTimeOffset.UtcNow - lastStatus >= StatusInterval || updates >= request.StageEnd)
                    {
                        WriteStatus(request.StatusFile, state, updates, saved, request, point, recent);
                        lastStatus = DateTimeOffset.UtcNow;
                    }
                    continue;
                }

                if (TryParseCheckpoint(line, out var checkpoint))
                {
                    saved = Math.Max(saved, checkpoint);
                    updates = Math.Max(updates, checkpoint);
                    WriteStatus(request.StatusFile, state, updates, saved, request, null, recent);
                    lastStatus = DateTimeOffset.UtcNow;
                }
            }
            await process.WaitForExitAsync(timed.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || timed.IsCancellationRequested)
        {
            cancelled = cancellation.IsCancellationRequested;
            timedOut = !cancelled;
            state = cancelled ? "cancelled" : "timeout";
            await StopOwnedProcessAsync(process).ConfigureAwait(false);
        }
        finally
        {
            timed.Cancel();
            try { await stderr.ConfigureAwait(false); } catch (OperationCanceledException) { }
            timed.Dispose();
        }

        var exitCode = process.HasExited ? process.ExitCode : -1;
        if (exitCode == 0 && !cancelled && !timedOut)
            state = updates >= request.StageEnd ? "complete" : "partial";
        WriteStatus(request.StatusFile, state, updates, saved, request, null, recent);
        if (state is "partial" or "timeout" or "cancelled" || exitCode != 0)
            WriteError(request.StatusFile, exitCode, errors.Text);
        if (cancelled) return 130;
        if (timedOut) return 124;
        return exitCode == 0 && updates >= request.StageEnd ? 0 : 2;
    }

    private static NativeTrainingRequest ReadRequest(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("Native training request was not found.", full);
        var bytes = File.ReadAllBytes(full);
        if (bytes.Length > 128 * 1024) throw new InvalidDataException("Native training request exceeds 128 KiB.");
        return JsonSerializer.Deserialize(bytes, NativeTrainingRequestJson.Default.NativeTrainingRequest)
            ?? throw new InvalidDataException("Native training request is empty.");
    }

    private static void ValidateRequest(NativeTrainingRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Executable) || !Path.IsPathFullyQualified(request.Executable) ||
            !request.Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(request.Executable))
            throw new InvalidDataException("Windows native training requires an existing absolute .exe path.");
        if (!Path.IsPathFullyQualified(request.WorkingDirectory) || !Directory.Exists(request.WorkingDirectory))
            throw new InvalidDataException("Native training working directory must be an existing absolute directory.");
        if (!Path.IsPathFullyQualified(request.StatusFile))
            throw new InvalidDataException("Native training status path must be absolute.");
        var statusParent = Path.GetDirectoryName(Path.GetFullPath(request.StatusFile));
        if (statusParent is null || !IsWithin(request.WorkingDirectory, statusParent))
            throw new InvalidDataException("Native training status must stay under the working directory.");
        if (request.Arguments.Length is < 1 or > MaximumArguments ||
            request.Arguments.Any(argument => argument.Contains('\0')) ||
            request.Arguments.Sum(argument => argument.Length) > MaximumArgumentBytes)
            throw new InvalidDataException("Native training argument bounds differ.");
        if (request.StageEnd is < 1 || request.Global < request.StageEnd || request.TimeoutSeconds is < 1 or > 86400)
            throw new InvalidDataException("Native training stage or timeout bounds differ.");
        if (request.ExecutableSha256 is not null &&
            (request.ExecutableSha256.Length != 64 || !request.ExecutableSha256.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("Pinned native training executable SHA-256 is invalid.");
        var forbidden = string.Join('\n', new[] { request.Executable }.Concat(request.Arguments));
        if (forbidden.Contains("wsl", StringComparison.OrdinalIgnoreCase) ||
            forbidden.Contains("docker", StringComparison.OrdinalIgnoreCase) ||
            forbidden.Contains("libcuda.so", StringComparison.OrdinalIgnoreCase) ||
            forbidden.Contains("/usr/", StringComparison.Ordinal))
            throw new InvalidDataException("Windows native training request cannot invoke WSL, Docker, or Linux paths.");
    }

    private static bool IsWithin(string root, string candidate)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullCandidate = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> HashExecutableAsync(string path, CancellationToken cancellation)
    {
        var info = new FileInfo(path);
        if (info.Length > 2L * 1024 * 1024 * 1024) throw new InvalidDataException("Native executable exceeds the hash bound.");
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.SequentialScan | FileOptions.Asynchronous);
        var hash = await SHA256.HashDataAsync(file, cancellation).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static Process Start(NativeTrainingRequest request)
    {
        var info = new ProcessStartInfo
        {
            FileName = request.Executable,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in request.Arguments) info.ArgumentList.Add(argument);
        var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the Windows native trainer.");
        Console.WriteLine($"native pid={process.Id} parent={Environment.ProcessId} utc={DateTimeOffset.UtcNow:O}");
        return process;
    }

    private static async Task StopOwnedProcessAsync(Process process)
    {
        if (process.HasExited) return;
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { return; }
        using var reap = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await process.WaitForExitAsync(reap.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private static async Task DrainErrorAsync(StreamReader reader, BoundedText target, CancellationToken cancellation)
    {
        try
        {
            while (await reader.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
                target.Append(line);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private static async IAsyncEnumerable<string> ReadLines(StreamReader reader,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        while (await reader.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
            yield return line;
    }

    private static bool TryParseUpdate(string line, out TrainingPoint point)
    {
        var match = UpdatePattern().Match(line);
        if (!match.Success) { point = default!; return false; }
        point = new(long.Parse(match.Groups["update"].Value, CultureInfo.InvariantCulture),
            double.Parse(match.Groups["loss"].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups["tokens"].Value, CultureInfo.InvariantCulture),
            double.Parse(match.Groups["elapsed"].Value, CultureInfo.InvariantCulture));
        return true;
    }

    private static bool TryParseCheckpoint(string line, out long checkpoint)
    {
        var match = CheckpointPattern().Match(line);
        checkpoint = match.Success ? long.Parse(match.Groups["update"].Value, CultureInfo.InvariantCulture) : 0;
        return match.Success;
    }

    private static void AddRecent(List<TrainingPoint> recent, TrainingPoint point)
    {
        recent.Add(point);
        if (recent.Count > RecentLimit) recent.RemoveAt(0);
    }

    private static void WriteStatus(string path, string state, long updates, long saved,
        NativeTrainingRequest request, TrainingPoint? point, IReadOnlyList<TrainingPoint> recent)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new InvalidDataException("Status path has no directory.");
        Directory.CreateDirectory(directory);
        var status = new TrainingStatus(state, DateTimeOffset.UtcNow, updates, saved, request.Global, request.Global, 1,
            point?.Loss, point?.Tokens, point?.ElapsedSeconds, recent.ToArray(), "windows-native", null, null, null, request.StageEnd);
        var pending = path + ".pending";
        File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(status, MonitorJson.Default.TrainingStatus));
        File.Move(pending, path, true);
    }

    private static void WriteError(string statusPath, int exitCode, string error)
    {
        var path = statusPath + ".error.txt";
        var content = $"exit_code={exitCode}{Environment.NewLine}{error}";
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    [GeneratedRegex(@"updates=(?<update>[0-9]+)/[0-9]+,.*?tokens=(?<tokens>[0-9]+),loss=(?<loss>[-+0-9.eE]+),elapsed=(?<elapsed>[-+0-9.eE]+)s", RegexOptions.CultureInvariant)]
    private static partial Regex UpdatePattern();

    [GeneratedRegex(@"complete checkpoint=(?<update>[0-9]+),", RegexOptions.CultureInvariant)]
    private static partial Regex CheckpointPattern();

    private sealed class BoundedText(int maximumBytes)
    {
        private readonly StringBuilder value = new();
        private readonly int maximum = maximumBytes;
        private int bytes;

        internal string Text => value.ToString();

        internal void Append(string line)
        {
            if (bytes >= maximum) return;
            var remaining = maximum - bytes;
            var text = line;
            if (Encoding.UTF8.GetByteCount(text) > remaining)
            {
                var low = 0;
                var high = text.Length;
                for (var search = 0; search < 32 && low < high; search++)
                {
                    var middle = low + (high - low + 1) / 2;
                    if (Encoding.UTF8.GetByteCount(text.AsSpan(0, middle)) <= remaining)
                        low = middle;
                    else
                        high = middle - 1;
                }
                text = text[..low];
            }
            value.Append(text);
            bytes += Encoding.UTF8.GetByteCount(text);
            if (bytes < maximum)
            {
                value.AppendLine();
                bytes++;
            }
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NativeTrainingRequest))]
internal partial class NativeTrainingRequestJson : JsonSerializerContext;
