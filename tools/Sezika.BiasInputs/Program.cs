using System.Diagnostics;
using Sezika.RepositoryTrainer;

try
{
    if (args is ["check"])
    {
        using var tiny = new RunBudget(20, null);
        BiasRows.Check(tiny);
        CorpusWorkflow.SnliInputChecks(tiny);
        return 0;
    }
    bool snli = args is ["snli-tiny" or "snli-dev" or "snli-next-tiny" or "snli-next", _, _, _, _, _, _, _];
    if ((!snli && !(args is ["tiny", _, _, _, _, _] or ["extract", _, _, _, _, _, _])) ||
        !int.TryParse(args[^2], out int seconds) || seconds is < 1 or > 1800)
        throw new ArgumentException("tiny|extract plan trainer unicode [new-rows.jsonl] seconds cancel-file, or snli-tiny|snli-dev|snli-next-tiny|snli-next plan trainer unicode rows.jsonl new-output seconds cancel-file");
    using var budget = new RunBudget(seconds, args[^1]);
    if (snli)
        CorpusWorkflow.SnliInputs(args[1], args[2], args[3], args[4], args[5],
            args[0] is "snli-tiny" or "snli-next-tiny", args[0] is "snli-next-tiny" or "snli-next", budget);
    else
        CorpusWorkflow.BiasInputs(args[1], args[2], args[3], args[0] == "tiny" ? null : args[4], budget);
    return 0;
}
catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled or deadline exceeded."); return 124; }
catch (Exception error) { Console.Error.WriteLine(error); return 1; }

namespace Sezika.RepositoryTrainer
{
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
