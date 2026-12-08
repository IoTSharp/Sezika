using System.Runtime.InteropServices;

internal sealed class ShutdownCancellation : IDisposable
{
    private readonly CancellationTokenSource source = new();
    private readonly ConsoleCancelEventHandler consoleHandler;
    private PosixSignalRegistration? termination;

    internal ShutdownCancellation()
    {
        consoleHandler = (_, signal) =>
        {
            signal.Cancel = true;
            source.Cancel();
        };
        Console.CancelKeyPress += consoleHandler;
        if (!OperatingSystem.IsWindows())
        {
            termination = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
            {
                signal.Cancel = true;
                source.Cancel();
            });
        }
    }

    internal CancellationToken Token => source.Token;

    public void Dispose()
    {
        termination?.Dispose();
        Console.CancelKeyPress -= consoleHandler;
        source.Dispose();
    }
}
