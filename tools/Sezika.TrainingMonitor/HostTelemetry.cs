using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed record HostTelemetrySample(DateTimeOffset AtUtc, double? GpuPercent, double? VramPercent,
    long? VramUsedMiB, long? VramTotalMiB, double? CpuPercent, double? RamPercent,
    long? RamUsedMiB, long? RamTotalMiB, double? GpuTemperatureC = null,
    double? CpuTemperatureC = null, double? ChassisTemperatureC = null);

internal sealed record HostTelemetryResponse(int SampleIntervalSeconds, DateTimeOffset? OldestUtc,
    DateTimeOffset? LatestUtc, HostTelemetrySample[] Samples);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HostTelemetrySample))]
[JsonSerializable(typeof(HostTelemetryResponse))]
internal sealed partial class HostTelemetryJson : JsonSerializerContext;

internal sealed partial class HostTelemetry(IConfiguration configuration, ILogger<HostTelemetry> logger) : IHostedService
{
    private const int IntervalSeconds = 15;
    private const int MaximumSamples = 24 * 60 * 60 / IntervalSeconds;
    private const int MaximumJournalBytes = 2 * 1024 * 1024;
    private const string LinuxNvidiaSmi = "/usr/bin/nvidia-smi";
    private const string DefaultGpuUuid = "GPU-e786e313-bc92-a63d-a833-f4e48cbafb66";
    private readonly object gate = new();
    private readonly Queue<HostTelemetrySample> samples = new();
    private readonly DateOnly?[] journalDates = new DateOnly?[2];
    private readonly CancellationTokenSource stop = new();
    private readonly string gpuUuid = configuration["HostTelemetryGpuUuid"] ??
        Environment.GetEnvironmentVariable("SEZIKA_GPU_UUID") ??
        (OperatingSystem.IsWindows() ? string.Empty : DefaultGpuUuid);
    private readonly string nvidiaSmi = configuration["HostTelemetryNvidiaSmi"] ??
        Environment.GetEnvironmentVariable("SEZIKA_NVIDIA_SMI") ??
        (OperatingSystem.IsWindows() ? "nvidia-smi.exe" : LinuxNvidiaSmi);
    private readonly string? directory = configuration["TrainingTelemetryDirectory"] ??
        Environment.GetEnvironmentVariable("STATE_DIRECTORY");
    private Timer? timer;
    private Task sampling = Task.CompletedTask;
    private CpuTicks? priorCpu;
    private CpuTicks? priorWindowsCpu;
    private DateTimeOffset? lastSampleUtc;
    private bool stopping;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        using var restore = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        restore.CancelAfter(TimeSpan.FromSeconds(5));
        try { RestoreHistory(restore.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Host telemetry history restore reached its deadline.");
        }
        timer = new Timer(_ => ScheduleSample(), null, TimeSpan.Zero, TimeSpan.FromSeconds(IntervalSeconds));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task last;
        lock (gate)
        {
            stopping = true;
            last = sampling;
        }
        timer?.Dispose();
        stop.Cancel();
        try { await last.WaitAsync(cancellationToken); }
        finally { stop.Dispose(); }
    }

    internal HostTelemetryResponse Read(int minutes)
    {
        var before = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 1440));
        lock (gate)
        {
            var retained = ReadRetained(DateTimeOffset.UtcNow);
            return new(IntervalSeconds, retained.FirstOrDefault()?.AtUtc, retained.LastOrDefault()?.AtUtc,
                retained.Where(sample => sample.AtUtc >= before).ToArray());
        }
    }

    private void ScheduleSample()
    {
        lock (gate)
        {
            if (!stopping && sampling.IsCompleted)
                sampling = SampleAsync(stop.Token);
        }
    }

    private async Task SampleAsync(CancellationToken token)
    {
        try
        {
            var at = DateTimeOffset.UtcNow;
            var cpu = CollectCpu();
            var ram = CollectRam();
            var gpu = await CollectGpu(token);
            token.ThrowIfCancellationRequested();
            var sample = new HostTelemetrySample(at, gpu.Percent, Percent(gpu.UsedMiB, gpu.TotalMiB),
                gpu.UsedMiB, gpu.TotalMiB, cpu, Percent(ram.UsedKiB, ram.TotalKiB),
                ram.UsedKiB / 1024, ram.TotalKiB / 1024, gpu.TemperatureC);
            lock (gate)
            {
                if (lastSampleUtc is { } last && last >= at)
                    return;
                if (samples.Count >= MaximumSamples)
                    samples.Dequeue();
                samples.Enqueue(sample);
                lastSampleUtc = at;
            }
            AppendHistory(sample, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            logger.LogWarning(error, "Could not store or collect a host telemetry sample.");
        }
    }

    private double? CollectCpu()
    {
        if (OperatingSystem.IsWindows())
            return CollectWindowsCpu();
        try
        {
            using var file = File.OpenText("/proc/stat");
            var line = file.ReadLine();
            if (line is null || !line.StartsWith("cpu ", StringComparison.Ordinal) ||
                line.Length > 1024)
                return null;
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 5)
                return null;
            ulong total = 0;
            ulong idle = 0;
            // Guest fields are already part of user/nice. Treat iowait as idle.
            for (var index = 1; index <= Math.Min(8, fields.Length - 1); index++)
            {
                if (!ulong.TryParse(fields[index], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
                    return null;
                total += ticks;
                if (index is 4 or 5)
                    idle += ticks;
            }
            var current = new CpuTicks(total, total - idle);
            var previous = priorCpu;
            priorCpu = current;
            if (previous is not { } old || total <= old.Total || current.Busy < old.Busy)
                return null;
            var elapsed = total - old.Total;
            var busy = current.Busy - old.Busy;
            return busy <= elapsed ? Math.Round(100d * busy / elapsed, 2) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            priorCpu = null;
            logger.LogDebug(error, "Host CPU counters unavailable.");
            return null;
        }
    }

    private double? CollectWindowsCpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return null;
        var current = new CpuTicks(kernel.Value + user.Value, kernel.Value + user.Value - idle.Value);
        var previous = priorWindowsCpu;
        priorWindowsCpu = current;
        if (previous is not { } old || current.Total <= old.Total || current.Busy < old.Busy)
            return null;
        var elapsed = current.Total - old.Total;
        var busy = current.Busy - old.Busy;
        return busy <= elapsed ? Math.Round(100d * busy / elapsed, 2) : null;
    }

    private (long? UsedKiB, long? TotalKiB) CollectRam()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref status)
                ? ((long)((status.TotalPhysical - status.AvailablePhysical) / 1024),
                    (long)(status.TotalPhysical / 1024))
                : default;
        }
        try
        {
            long? total = null;
            long? available = null;
            using var file = File.OpenText("/proc/meminfo");
            for (var index = 0; index < 64 && file.ReadLine() is { } line; index++)
            {
                if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                    total = ParseMemory(line.AsSpan("MemTotal:".Length));
                else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                    available = ParseMemory(line.AsSpan("MemAvailable:".Length));
                if (total is > 0 && available is >= 0 && available <= total)
                    return (total - available, total);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(error, "Host memory counters unavailable.");
        }
        return default;
    }

    private static long? ParseMemory(ReadOnlySpan<char> field)
    {
        field = field.Trim();
        return field.EndsWith("kB", StringComparison.Ordinal) &&
            long.TryParse(field[..^2].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value : null;
    }

    private async Task<(double? Percent, long? UsedMiB, long? TotalMiB, double? TemperatureC)> CollectGpu(CancellationToken token)
    {
        if (gpuUuid.Length != 40 ||
            !gpuUuid.StartsWith("GPU-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(gpuUuid[4..], "D", out var uuid))
            return default;

        const string fields = "--query-gpu=utilization.gpu,memory.used,memory.total,temperature.gpu";
        const string csv = "--format=csv,noheader,nounits";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var info = new ProcessStartInfo(nvidiaSmi)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            info.ArgumentList.Add("--id=GPU-" + uuid.ToString("D"));
            info.ArgumentList.Add(fields);
            info.ArgumentList.Add(csv);
            using var process = Process.Start(info);
            if (process is null)
                return default;
            logger.LogDebug("Started GPU sampler PID {Pid} parent {Parent} at {StartedUtc} {Executable} {Arguments}",
                process.Id, Environment.ProcessId, DateTimeOffset.UtcNow, nvidiaSmi, string.Join(' ', info.ArgumentList));
            try
            {
                var stdout = new char[1024];
                var stderr = new char[1024];
                var output = process.StandardOutput.ReadBlockAsync(stdout.AsMemory(), limit.Token).AsTask();
                var errors = process.StandardError.ReadBlockAsync(stderr.AsMemory(), limit.Token).AsTask();
                await Task.WhenAll(output, errors, process.WaitForExitAsync(limit.Token));
                if (process.ExitCode != 0 || output.Result >= stdout.Length)
                    return default;
                var columns = new string(stdout, 0, output.Result).Trim().Split(',');
                if (columns.Length != 4)
                    return default;
                var utilization = double.TryParse(columns[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                    value is >= 0 and <= 100 ? (double?)value : null;
                var used = long.TryParse(columns[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var usedMiB) &&
                    usedMiB >= 0 ? (long?)usedMiB : null;
                var total = long.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var totalMiB) &&
                    totalMiB > 0 ? (long?)totalMiB : null;
                var temperature = double.TryParse(columns[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var temperatureC) &&
                    temperatureC is >= -20 and <= 150 ? (double?)temperatureC : null;
                return (utilization, used, total, temperature);
            }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await process.WaitForExitAsync(cleanup.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            logger.LogDebug("GPU telemetry command reached its sample deadline.");
            return default;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger.LogDebug(error, "GPU telemetry command unavailable.");
            return default;
        }
    }

    private HostTelemetrySample[] ReadRetained(DateTimeOffset now) =>
        samples.Where(sample => sample.AtUtc >= now.AddHours(-24) && sample.AtUtc <= now).ToArray();

    private void RestoreHistory(CancellationToken token)
    {
        if (directory is null)
            return;
        var now = DateTimeOffset.UtcNow;
        var earliest = now.AddHours(-24);
        var restored = new List<HostTelemetrySample>(MaximumSamples);
        for (var slot = 0; slot < journalDates.Length; slot++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var path = Journal(slot);
                var file = new FileInfo(path);
                if (!file.Exists || file.Length > MaximumJournalBytes)
                    continue;
                foreach (var line in File.ReadLines(path).Take(MaximumSamples + 360))
                {
                    token.ThrowIfCancellationRequested();
                    if (line.Length is < 2 or > 1024)
                        continue;
                    HostTelemetrySample? sample;
                    try { sample = JsonSerializer.Deserialize(line, HostTelemetryJson.Default.HostTelemetrySample); }
                    catch (JsonException) { continue; }
                    if (sample is null || sample.AtUtc < earliest || sample.AtUtc > now)
                        continue;
                    var date = DateOnly.FromDateTime(sample.AtUtc.UtcDateTime);
                    if ((date.DayNumber & 1) != slot)
                        continue;
                    journalDates[slot] = date;
                    restored.Add(sample);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                logger.LogWarning(error, "Could not restore host telemetry history.");
            }
        }
        foreach (var sample in restored.OrderBy(value => value.AtUtc).DistinctBy(value => value.AtUtc).TakeLast(MaximumSamples))
        {
            samples.Enqueue(sample);
            lastSampleUtc = sample.AtUtc;
        }
    }

    private void AppendHistory(HostTelemetrySample sample, CancellationToken token)
    {
        if (directory is null)
            return;
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        var date = DateOnly.FromDateTime(sample.AtUtc.UtcDateTime);
        var slot = date.DayNumber & 1;
        using var file = new FileStream(Journal(slot), journalDates[slot] == date ? FileMode.OpenOrCreate : FileMode.Create,
            FileAccess.ReadWrite, FileShare.Read);
        journalDates[slot] = date;
        if (file.Length > MaximumJournalBytes - 1024)
            throw new IOException("Daily host telemetry journal exceeded its size bound.");
        if (file.Length > 0)
        {
            file.Seek(-1, SeekOrigin.End);
            if (file.ReadByte() != '\n')
                file.WriteByte((byte)'\n');
        }
        JsonSerializer.Serialize(file, sample, HostTelemetryJson.Default.HostTelemetrySample);
        file.WriteByte((byte)'\n');
    }

    private string Journal(int slot) => Path.Combine(directory!, $"host-telemetry-{slot}.jsonl");

    private static double? Percent(long? used, long? total) =>
        used is >= 0 && total is > 0 && used <= total ? Math.Round(100d * used.Value / total.Value, 2) : null;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out SystemFileTime idle, out SystemFileTime kernel, out SystemFileTime user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct SystemFileTime
    {
        private readonly uint low;
        private readonly uint high;

        internal ulong Value => ((ulong)high << 32) | low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Length;
        internal uint MemoryLoad;
        internal ulong TotalPhysical;
        internal ulong AvailablePhysical;
        internal ulong TotalPageFile;
        internal ulong AvailablePageFile;
        internal ulong TotalVirtual;
        internal ulong AvailableVirtual;
        internal ulong AvailableExtendedVirtual;
    }

    private readonly record struct CpuTicks(ulong Total, ulong Busy);
}
