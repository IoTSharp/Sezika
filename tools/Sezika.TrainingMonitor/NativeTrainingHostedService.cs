using Microsoft.Extensions.Hosting;

internal sealed class NativeTrainingHostedService(NativeTrainingRequest request,
    IHostApplicationLifetime lifetime, ILogger<NativeTrainingHostedService> logger) : BackgroundService
{
    private TrainingStatus? current;
    internal TrainingStatus? Current => Volatile.Read(ref current);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        try
        {
            await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            if (request.AutoContinue)
            {
                await new NativeTrainingContinuation(request, logger).RunAsync(Observe, stoppingToken)
                    .ConfigureAwait(false);
                return;
            }
            var exitCode = await NativeTrainingWorker.RunAsync(request, stoppingToken, Observe).ConfigureAwait(false);
            if (exitCode != 0)
                logger.LogWarning("Windows native training worker exited with code {ExitCode}.", exitCode);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
            UnauthorizedAccessException or TimeoutException or ArgumentException or PlatformNotSupportedException or
            System.Text.Json.JsonException or FormatException or OverflowException or
            System.ComponentModel.Win32Exception)
        {
            logger.LogError(error, "Windows native training worker failed.");
            var last = Current;
            Volatile.Write(ref current, last is null
                ? new("failed", DateTimeOffset.UtcNow, request.StartUpdates, request.StartUpdates,
                    request.Global, request.Global, request.Attempt, null, null, null, [], "windows-native",
                    StageEnd: request.StageEnd)
                : last with { State = "failed", UpdatedUtc = DateTimeOffset.UtcNow });
        }
    }

    private void Observe(TrainingStatus status) => Volatile.Write(ref current, status);
}
