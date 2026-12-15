using System.Diagnostics;
using Sezika.RepositoryTrainer;

try
{
    if (args is ["check", var receipt])
    {
        using var tiny = new RunBudget(30, null);
        CorpusWorkflow.CleanChecks(tiny);
        CorpusWorkflow.DiagnosticChecks(receipt, tiny);
        return 0;
    }
    if (args.Length != 11 || args[0] != "evaluate" ||
        !int.TryParse(args[9], out int seconds) || seconds is < 1 or > 3600)
        throw new ArgumentException("evaluate plan plan-sha trainer checkpoint-dir cursor-sha unicode-audit audit-sha report seconds cancel-file");
    using var budget = new RunBudget(seconds, args[10]);
    CorpusWorkflow.CleanDevelopment(args[1], args[2], args[3], args[4], args[5], args[6], args[7], args[8], budget);
    return 0;
}
catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled or deadline exceeded."); return 124; }
catch (Exception error) { Console.Error.WriteLine(error); return 1; }

namespace Sezika.RepositoryTrainer
{
    // The repository trainer's RunBudget is in its top-level CLI. Preserve the same
    // bounded contract in this separate entry point without modifying the trainer.
    internal sealed class RunBudget : IDisposable
    {
        readonly CancellationTokenSource source;
        readonly Stopwatch timer = Stopwatch.StartNew();
        readonly int limit;
        readonly ConsoleCancelEventHandler interrupt;
        internal string? CancelFile { get; }
        internal CancellationToken Token => source.Token;
        internal double RemainingSeconds => Math.Max(0, limit - timer.Elapsed.TotalSeconds);

        internal RunBudget(int seconds, string? cancel)
        {
            limit = seconds;
            CancelFile = cancel;
            source = new(TimeSpan.FromSeconds(seconds));
            interrupt = (_, e) => { e.Cancel = true; source.Cancel(); };
            Console.CancelKeyPress += interrupt;
        }

        internal void Check()
        {
            Token.ThrowIfCancellationRequested();
            if (RemainingSeconds <= 0 || File.Exists(CancelFile)) throw new OperationCanceledException();
        }

        public void Dispose()
        {
            Console.CancelKeyPress -= interrupt;
            source.Dispose();
        }
    }
}
