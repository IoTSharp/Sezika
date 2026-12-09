using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed record TrainingTimelineSample(DateTimeOffset AtUtc, long Updates, long? Saved,
    long? Verified, double? Loss, long? LossUpdate, int? Attempt, string? Source = null, string? State = null);

internal sealed record TrainingTimelineResponse(DateTimeOffset GeneratedUtc, DateTimeOffset? StartedUtc,
    double? ElapsedSeconds, double? StageElapsedSeconds, double? RemainingSeconds,
    DateTimeOffset? EstimatedCompletionUtc, double? UpdatesPerSecond, double? RateWindowSeconds,
    long? RateWindowUpdates, string RateState, string? RateSource, int SamplePeriodSeconds,
    TrainingTimelineSample[] Samples);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TrainingTimelineResponse))]
[JsonSerializable(typeof(TrainingTimelineSample))]
[JsonSerializable(typeof(TrainingTimelineSample[]))]
internal sealed partial class TrainingTimelineJson : JsonSerializerContext;

internal sealed class TrainingTimeline(IConfiguration configuration, ILogger<TrainingTimeline> logger) : IHostedService
{
    private const int SampleSeconds = 10;
    private const int MaximumSamples = 21_600;
    private const int MaximumJournalBytes = 4 * 1024 * 1024;
    private const int MaximumSeedBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(1);
    private static readonly TimeSpan StatusMaxAge = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MaxProgressGap = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxRateWindow = TimeSpan.FromMinutes(30);
    private readonly object gate = new();
    private readonly LinkedList<TrainingTimelineSample> samples = new();
    private readonly string statusPath = configuration["TrainingStatusFile"] ??
        throw new InvalidOperationException("TrainingStatusFile is required.");
    private readonly string? seedPath = configuration["TrainingTimelineSeedFile"];
    private readonly string? directory = configuration["TrainingTelemetryDirectory"] ??
        Environment.GetEnvironmentVariable("STATE_DIRECTORY");
    private readonly DateTimeOffset? started = ParseStart(configuration["TrainingStartedUtc"]);
    private readonly DateOnly?[] journalDates = new DateOnly?[2];
    private readonly CancellationTokenSource stop = new();
    private Timer? timer;
    private Task sampling = Task.CompletedTask;
    private bool stopping;
    private TrainingStatus? current;
    private long? lastLossUpdate;
    private int? lastLossAttempt;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        RestoreHistory(cancellationToken);
        timer = new Timer(_ => ScheduleSample(), null, TimeSpan.Zero, TimeSpan.FromSeconds(SampleSeconds));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task inflight;
        lock (gate)
        {
            stopping = true;
            inflight = sampling;
        }
        timer?.Dispose();
        stop.Cancel();
        try { await inflight.WaitAsync(cancellationToken); }
        finally { stop.Dispose(); }
    }

    private void ScheduleSample()
    {
        lock (gate)
        {
            if (!stopping && sampling.IsCompleted)
                sampling = SampleOnTick(stop.Token);
        }
    }

    private async Task SampleOnTick(CancellationToken stoppingToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        await Sample(budget.Token);
    }

    internal TrainingTimelineResponse Read(int minutes)
    {
        var now = DateTimeOffset.UtcNow;
        var lower = now - TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 1440));
        lock (gate)
        {
            var status = current;
            var terminal = status?.State == "complete" && status.Updates >= status.Global;
            var elapsedUntil = terminal ? status!.UpdatedUtc : now;
            double? elapsed = started is { } start ? Math.Max(0, (elapsedUntil - start).TotalSeconds) : null;
            var maxAge = status?.State == "verifying" ? TimeSpan.FromMinutes(2) : StatusMaxAge;
            var state = status is null || (!terminal && now - status.UpdatedUtc > maxAge) ? "stale" :
                terminal ? "complete" : status.State is "validating" or "verifying" or "resuming" ? status.State :
                status.State == "training" ? "collecting" : "paused";
            var rate = state == "collecting" ? EstimateRate(now, status!) : null;
            if (rate is not null)
                state = "estimated";
            else if (state == "collecting" && IsStalled(now, status!))
                state = "stalled";
            double? remaining = terminal ? 0 : rate is null ? null : (status!.Global - status.Updates) / rate.Speed;
            // Keep the estimate visible without overflowing the UTC timestamp for a very slow sample.
            DateTimeOffset? completion = terminal ? status!.UpdatedUtc :
                remaining is >= 0 && remaining < (DateTimeOffset.MaxValue - now).TotalSeconds
                    ? now.AddSeconds(remaining.Value) : null;
            var stageElapsed = state is "collecting" or "estimated" or "stalled" ? status?.ElapsedSeconds : null;
            return new(now, started, elapsed, stageElapsed, remaining, completion, rate?.Speed, rate?.Seconds,
                rate?.Updates, state, rate?.Source, SampleSeconds,
                samples.Where(sample => sample.AtUtc >= lower && sample.AtUtc <= now).ToArray());
        }
    }

    private RateEstimate? EstimateRate(DateTimeOffset now, TrainingStatus status)
    {
        if (status.Updates >= status.Global || samples.Last is not { } latest ||
            latest.Value.Attempt != status.Attempt || latest.Value.Source != "observed" ||
            latest.Value.AtUtc != status.UpdatedUtc || now - latest.Value.AtUtc > StatusMaxAge)
            return null;

        // Rates use only net step advancement in a contiguous part of the current attempt.
        // Work lost to a rollback or an unobserved gap is excluded from the estimate.
        var end = latest.Value;
        var lower = now - MaxRateWindow;
        var newer = end;
        TrainingTimelineSample? chosen = null;
        DateTimeOffset? lastAdvance = null;
        var containsSeed = false;
        var entry = latest.Previous;
        for (var examined = 0; examined < MaximumSamples && entry is not null; examined++, entry = entry.Previous)
        {
            var sample = entry.Value;
            if (sample.Attempt != status.Attempt || sample.State != "training" || sample.Updates > newer.Updates ||
                sample.AtUtc < lower || newer.AtUtc - sample.AtUtc > MaxProgressGap)
                break;

            if (sample.Source == "trainer-log" && chosen is not null && !containsSeed)
                break;

            if (sample.Updates < newer.Updates)
                lastAdvance ??= newer.AtUtc;
            containsSeed |= sample.Source == "trainer-log";
            if (end.Updates > sample.Updates && end.AtUtc - sample.AtUtc >= TimeSpan.FromSeconds(30))
                chosen = sample;
            newer = sample;
        }

        if (chosen is null || lastAdvance is null || now - lastAdvance > MaxProgressGap)
            return null;
        var seconds = (end.AtUtc - chosen.AtUtc).TotalSeconds;
        var updates = end.Updates - chosen.Updates;
        return new(updates / seconds, seconds, updates, containsSeed ? "trainer-log" : "observed");
    }

    private bool IsStalled(DateTimeOffset now, TrainingStatus status)
    {
        var newer = samples.Last;
        if (newer?.Value is not { Source: "observed" } latest || latest.AtUtc != status.UpdatedUtc)
            return false;
        var at = latest.AtUtc;
        var entry = newer.Previous;
        for (var examined = 0; examined < MaximumSamples && entry is not null; examined++, entry = entry.Previous)
        {
            var sample = entry.Value;
            if (sample.Attempt != status.Attempt || sample.State != "training" || sample.Updates != latest.Updates ||
                at - sample.AtUtc > MaxProgressGap)
                return false;
            if (now - sample.AtUtc >= MaxProgressGap)
                return true;
            at = sample.AtUtc;
        }
        return false;
    }

    private async Task Sample(CancellationToken token)
    {
        try
        {
            await using var stream = new FileStream(statusPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, options: FileOptions.Asynchronous);
            if (stream.Length > 64 * 1024)
                return;
            var status = await JsonSerializer.DeserializeAsync(stream, MonitorJson.Default.TrainingStatus, token);
            if (status is null || status.Global < 1 || status.Updates < 0 || status.Updates > status.Global ||
                status.UpdatedUtc > DateTimeOffset.UtcNow.AddSeconds(2))
                return;

            TrainingTimelineSample sample;
            lock (gate)
            {
                current = status;
                if (samples.Last is { Value.AtUtc: var last } && last >= status.UpdatedUtc)
                    return;

                var point = status.Recent?.LastOrDefault();
                var newLoss = point is not null && double.IsFinite(point.Loss) &&
                    (point.Update != lastLossUpdate || status.Attempt != lastLossAttempt);
                sample = new(status.UpdatedUtc, status.Updates, status.Saved, status.Verified,
                    newLoss ? point!.Loss : null, newLoss ? point!.Update : null, status.Attempt, "observed", status.State);
                Add(sample, DateTimeOffset.UtcNow);
            }
            await AppendHistory(sample, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogDebug(error, "Training status or the timeline history is temporarily unavailable.");
        }
    }

    private void Add(TrainingTimelineSample sample, DateTimeOffset now)
    {
        var lower = now - MaxAge;
        if (sample.AtUtc < lower || sample.AtUtc > now.AddSeconds(2) || sample.Updates < 0 ||
            sample.Saved < 0 || sample.Verified < 0 || (sample.Loss is { } loss && !double.IsFinite(loss)))
            return;
        for (var count = 0; count < MaximumSamples && samples.First is { } first &&
            (first.Value.AtUtc < lower || samples.Count >= MaximumSamples); count++)
            samples.RemoveFirst();
        samples.AddLast(sample);
        if (sample.LossUpdate is { } update)
        {
            lastLossUpdate = update;
            lastLossAttempt = sample.Attempt;
        }
    }

    private void RestoreHistory(CancellationToken stoppingToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var token = budget.Token;
        var restored = new SortedDictionary<DateTimeOffset, TrainingTimelineSample>();
        var now = DateTimeOffset.UtcNow;
        if (!string.IsNullOrEmpty(seedPath))
        {
            try
            {
                using var input = File.OpenRead(seedPath);
                if (input.Length > MaximumSeedBytes)
                    throw new InvalidDataException("Training timeline seed exceeds the byte bound.");
                var seed = JsonSerializer.Deserialize(input, TrainingTimelineJson.Default.TrainingTimelineSampleArray);
                if (seed is not null && seed.Length <= MaximumSamples)
                {
                    foreach (var sample in seed)
                    {
                        token.ThrowIfCancellationRequested();
                        if (sample is not null)
                            restored[sample.AtUtc] = sample with { Source = "trainer-log", State = "training" };
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                JsonException or OperationCanceledException)
            {
                logger.LogWarning(error, "Could not load imported training timeline history.");
            }
        }

        if (!string.IsNullOrEmpty(directory))
        {
            for (var index = 0; index < journalDates.Length; index++)
            {
                try
                {
                    using var input = File.OpenRead(JournalPath(index));
                    if (input.Length > MaximumJournalBytes)
                        continue;
                    using var reader = new StreamReader(input, Encoding.UTF8);
                    if (!DateOnly.TryParseExact(reader.ReadLine(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date))
                        continue;
                    journalDates[index] = date;
                    for (var count = 0; count < MaximumSamples && reader.ReadLine() is { } line; count++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (line.Length > 2048)
                            continue;
                        try
                        {
                            var sample = JsonSerializer.Deserialize(line, TrainingTimelineJson.Default.TrainingTimelineSample);
                            if (sample is not null && DateOnly.FromDateTime(sample.AtUtc.UtcDateTime) == date)
                                restored[sample.AtUtc] = sample;
                        }
                        catch (JsonException) { continue; }
                    }
                }
                catch (FileNotFoundException) { }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    logger.LogDebug(error, "Could not load the training timeline journal.");
                }
            }
        }

        lock (gate)
        {
            foreach (var sample in restored.Values.TakeLast(MaximumSamples))
                Add(sample, now);
        }
    }

    private async Task AppendHistory(TrainingTimelineSample sample, CancellationToken token)
    {
        if (string.IsNullOrEmpty(directory))
            return;
        var date = DateOnly.FromDateTime(sample.AtUtc.UtcDateTime);
        var index = date.DayNumber % journalDates.Length;
        var path = JournalPath(index);
        if (journalDates[index] != date)
        {
            await File.WriteAllTextAsync(path, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "\n", token);
            journalDates[index] = date;
        }
        if (new FileInfo(path).Length < MaximumJournalBytes - 2048)
            await File.AppendAllTextAsync(path,
                JsonSerializer.Serialize(sample, TrainingTimelineJson.Default.TrainingTimelineSample) + "\n", token);
    }

    private string JournalPath(int index) => Path.Combine(directory!, $"training-timeline-{index}.jsonl");

    private static DateTimeOffset? ParseStart(string? value) => DateTimeOffset.TryParse(value,
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start)
        ? start : null;

    private sealed record RateEstimate(double Speed, double Seconds, long Updates, string Source);
}
