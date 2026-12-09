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
    string? ExecutableSha256 = null,
    long StartUpdates = 0,
    int Attempt = 1,
    bool AutoContinue = false,
    long? ContinuationStageUpdates = null);

internal static partial class NativeTrainingWorker
{
    private const int RecentLimit = 48;
    private const int MaximumArguments = 64;
    private const int MaximumArgumentBytes = 32 * 1024;
    private const int MaximumErrorBytes = 64 * 1024;
    private const int BufferChars = 4096;
    private const int MaximumReads = 1_000_000;
    private static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SafeStopGrace = TimeSpan.FromSeconds(180);

    internal static async Task<NativeTrainingRequest> LoadValidatedRequest(string requestPath, CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The Windows native worker requires Windows.");

        var request = ReadRequest(requestPath);
        ValidateRequest(request);
        var executableSha = await HashExecutableAsync(request.Executable, cancellation).ConfigureAwait(false);
        if (request.ExecutableSha256 is not null &&
            !string.Equals(request.ExecutableSha256, executableSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Native training executable SHA-256 differs from the pinned request.");
        return request;
    }

    internal static async Task<int> RunAsync(string requestPath, CancellationToken cancellation,
        Action<TrainingStatus>? observer = null) =>
        await RunAsync(await LoadValidatedRequest(requestPath, cancellation).ConfigureAwait(false), cancellation, observer)
            .ConfigureAwait(false);

    internal static async Task<int> RunAsync(NativeTrainingRequest request, CancellationToken cancellation,
        Action<TrainingStatus>? observer = null)
    {
        var recent = new List<TrainingPoint>(RecentLimit);
        var updates = request.StartUpdates;
        var saved = request.StartUpdates;
        var state = "starting";
        var lastStatus = Stopwatch.StartNew();
        TrainingPoint? latestPoint = null;
        var errors = new BoundedText(MaximumErrorBytes);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(request.TimeoutSeconds));
        using var stopGrace = new CancellationTokenSource();
        using var io = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stopGrace.Token);
        var stopPath = FindStopPath(request);
        Process? process = null;
        Task? stderr = null;
        string? failure = null;
        var exitCode = -1;
        var stopped = false;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            WriteStatus(request.StatusFile, state, updates, saved, request, null, recent, observer);
            process = Start(request);
            state = "training";
            stderr = DrainErrorAsync(process.StandardError, errors, io.Token);
            using var stop = cancellation.Register(() => RequestSafeStop(stopPath, stopGrace));
            await foreach (var line in ReadLines(process.StandardOutput, io.Token).ConfigureAwait(false))
            {
                if (TryParseUpdate(line, request, out var point))
                {
                    if (point.Update <= updates || point.Update > request.StageEnd ||
                        (latestPoint is null && request.StartUpdates > 0 && point.Update != request.StartUpdates + 1) ||
                        (latestPoint is not null && point.ElapsedSeconds < latestPoint.ElapsedSeconds))
                        throw new InvalidDataException("Native training progress disagrees with the requested stage.");
                    updates = point.Update;
                    latestPoint = point;
                    AddRecent(recent, point);
                    if (recent.Count == 1 || lastStatus.Elapsed >= StatusInterval || updates == request.StageEnd)
                    {
                        WriteStatus(request.StatusFile, state, updates, saved, request, latestPoint, recent, observer);
                        lastStatus.Restart();
                    }
                    continue;
                }

                if (TryParseCheckpoint(line, out var checkpoint))
                {
                    if (checkpoint < saved || checkpoint < updates || checkpoint > request.StageEnd)
                        throw new InvalidDataException("Native training checkpoint escaped the requested stage bounds.");
                    saved = checkpoint;
                    updates = checkpoint;
                    WriteStatus(request.StatusFile, state, updates, saved, request, latestPoint, recent, observer);
                    lastStatus.Restart();
                }
            }
            await process.WaitForExitAsync(io.Token).ConfigureAwait(false);
            exitCode = process.ExitCode;
            stopped = cancellation.IsCancellationRequested;
            state = stopped ? "cancelled" : exitCode != 0 ? "failed" : saved != request.StageEnd ? "partial" :
                saved == request.Global ? "complete" : "stage-complete";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || io.IsCancellationRequested)
        {
            stopped = cancellation.IsCancellationRequested;
            state = stopped ? "cancelled" : "timeout";
        }
        catch (Exception error)
        {
            state = "failed";
            failure = error.Message;
        }
        finally
        {
            try
            {
                if (process is not null)
                    await StopOwnedProcessAsync(process).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                state = "failed";
                failure = error.Message;
            }
            finally
            {
                io.Cancel();
                if (stderr is not null)
                {
                    try { await stderr.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (io.IsCancellationRequested) { }
                    catch (IOException error)
                    {
                        state = "failed";
                        failure ??= error.Message;
                    }
                }
                process?.Dispose();
            }
        }

        if (failure is not null)
        {
            errors.Append(failure);
            Console.Error.WriteLine(failure);
        }
        WriteStatus(request.StatusFile, state, updates, saved, request, latestPoint, recent, observer);
        if (state is "partial" or "timeout" or "cancelled" or "failed")
            WriteError(request.StatusFile, exitCode, errors.Text);
        if (stopped) return 130;
        if (state == "timeout") return 124;
        return state is "complete" or "stage-complete" ? 0 : 2;
    }

    private static NativeTrainingRequest ReadRequest(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("Native training request was not found.", full);
        using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > 128 * 1024) throw new InvalidDataException("Native training request exceeds 128 KiB.");
        return JsonSerializer.Deserialize(file, NativeTrainingRequestJson.Default.NativeTrainingRequest)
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
        if (request.StartUpdates < 0 || request.StageEnd < 1 || request.StartUpdates > request.StageEnd ||
            request.Global < request.StageEnd || request.TimeoutSeconds is < 1 or > 86400)
            throw new InvalidDataException("Native training stage or timeout bounds differ.");
        if (request.Attempt < 1)
            throw new InvalidDataException("Native training attempt must be positive.");
        if (request.ExecutableSha256 is not null &&
            (request.ExecutableSha256.Length != 64 || !request.ExecutableSha256.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("Pinned native training executable SHA-256 is invalid.");
        var forbidden = string.Join('\n', new[] { request.Executable }.Concat(request.Arguments));
        if (forbidden.Contains("wsl", StringComparison.OrdinalIgnoreCase) ||
            forbidden.Contains("docker", StringComparison.OrdinalIgnoreCase) ||
            forbidden.Contains("libcuda.so", StringComparison.OrdinalIgnoreCase) ||
            forbidden.Contains("/usr/", StringComparison.Ordinal))
            throw new InvalidDataException("Windows native training request cannot invoke WSL, Docker, or Linux paths.");
        _ = FindStopPath(request);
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
        var arguments = JsonSerializer.Serialize(request.Arguments, NativeTrainingRequestJson.Default.StringArray);
        Console.WriteLine($"native pid={process.Id} parent={Environment.ProcessId} utc={DateTimeOffset.UtcNow:O} exe={request.Executable} argv={arguments}");
        return process;
    }

    private static async Task StopOwnedProcessAsync(Process process)
    {
        if (process.HasExited) return;
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { return; }
        using var reap = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(reap.Token).ConfigureAwait(false);
    }

    private static string? FindStopPath(NativeTrainingRequest request)
    {
        var index = Array.IndexOf(request.Arguments, "--stop-file");
        if (index < 0) return null;
        if (index + 1 >= request.Arguments.Length || !Path.IsPathFullyQualified(request.Arguments[index + 1]))
            throw new InvalidDataException("Native training stop file must have an absolute path.");
        var stopPath = Path.GetFullPath(request.Arguments[index + 1]);
        if (!IsWithin(request.WorkingDirectory, Path.GetDirectoryName(stopPath) ?? "") ||
            !Directory.Exists(Path.GetDirectoryName(stopPath)))
            throw new InvalidDataException("Native training stop file must stay under the working directory.");
        return stopPath;
    }

    private static void RequestSafeStop(string? stopPath, CancellationTokenSource grace)
    {
        if (stopPath is null)
        {
            grace.Cancel();
            return;
        }

        try
        {
            using var stop = new FileStream(stopPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }
        catch (IOException) when (File.Exists(stopPath)) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Native training STOP could not be written: {error.Message}");
            grace.Cancel();
            return;
        }
        grace.CancelAfter(SafeStopGrace);
    }

    private static async Task DrainErrorAsync(StreamReader reader, BoundedText target, CancellationToken cancellation)
    {
        var buffer = new char[BufferChars];
        for (var read = 0; read < MaximumReads; read++)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false);
            if (count == 0) return;
            target.Append(new string(buffer, 0, count));
        }
        throw new IOException("Native training error stream exceeded its read limit.");
    }

    private static async IAsyncEnumerable<string> ReadLines(StreamReader reader,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        var buffer = new char[BufferChars];
        var line = new StringBuilder(BufferChars);
        for (var read = 0; read < MaximumReads; read++)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false);
            if (count == 0)
            {
                if (line.Length > 0) yield return line.ToString().TrimEnd('\r');
                yield break;
            }
            for (var index = 0; index < count; index++)
            {
                var character = buffer[index];
                if (character == '\n')
                {
                    yield return line.ToString().TrimEnd('\r');
                    line.Clear();
                }
                else
                {
                    if (line.Length >= BufferChars)
                        throw new IOException("Native training output line exceeded its size limit.");
                    line.Append(character);
                }
            }
        }
        throw new IOException("Native training output stream exceeded its read limit.");
    }

    private static bool TryParseUpdate(string line, NativeTrainingRequest request, out TrainingPoint point)
    {
        var match = UpdatePattern().Match(line);
        if (!match.Success) { point = default!; return false; }
        if (long.Parse(match.Groups["global"].Value, CultureInfo.InvariantCulture) != request.Global ||
            long.Parse(match.Groups["stageEnd"].Value, CultureInfo.InvariantCulture) != request.StageEnd)
            throw new InvalidDataException("Native training output global target or stage end differs from its request.");
        point = new(long.Parse(match.Groups["update"].Value, CultureInfo.InvariantCulture),
            double.Parse(match.Groups["loss"].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups["tokens"].Value, CultureInfo.InvariantCulture),
            double.Parse(match.Groups["elapsed"].Value, CultureInfo.InvariantCulture));
        if (!double.IsFinite(point.Loss) || !double.IsFinite(point.ElapsedSeconds) || point.ElapsedSeconds < 0 || point.Tokens < 1)
            throw new InvalidDataException("Native training output contains an invalid metric.");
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
        NativeTrainingRequest request, TrainingPoint? point, IReadOnlyList<TrainingPoint> recent,
        Action<TrainingStatus>? observer = null)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new InvalidDataException("Status path has no directory.");
        Directory.CreateDirectory(directory);
        var status = new TrainingStatus(state, DateTimeOffset.UtcNow, updates, saved, request.Global, request.Global, request.Attempt,
            point?.Loss, point?.Tokens, point?.ElapsedSeconds, recent.ToArray(), "windows-native", null, null, null, request.StageEnd);
        var pending = path + ".pending";
        File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(status, MonitorJson.Default.TrainingStatus));
        File.Move(pending, path, true);
        observer?.Invoke(status);
    }

    private static void WriteError(string statusPath, int exitCode, string error)
    {
        var path = statusPath + ".error.txt";
        var content = $"exit_code={exitCode}{Environment.NewLine}{error}";
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    [GeneratedRegex(@"^train-corpus updates=(?<update>[0-9]+)/(?<global>[0-9]+),phase_end=(?<stageEnd>[0-9]+),epoch=[0-9]+,tokens=(?<tokens>[0-9]+),loss=(?<loss>[-+0-9.eE]+),elapsed=(?<elapsed>[-+0-9.eE]+)s$", RegexOptions.CultureInvariant)]
    private static partial Regex UpdatePattern();

    [GeneratedRegex(@"^complete checkpoint=(?<update>[0-9]+),", RegexOptions.CultureInvariant)]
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
[JsonSerializable(typeof(string[]))]
internal partial class NativeTrainingRequestJson : JsonSerializerContext;
