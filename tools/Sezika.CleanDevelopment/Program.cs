using System.Diagnostics;
using Sezika.RepositoryTrainer;

try
{
    if (args.Length > 0 && args[0] == "civil-trial")
        return CorpusWorkflow.CivilTrial(args);
    if (args.Length > 0 && args[0] == "encoder-trial")
        return CorpusWorkflow.EncoderTrial(args);
    if (args.Length > 0 && args[0] == "cache-probe")
        return CorpusWorkflow.CacheProbe(args);
    if (args.Length > 0 && args[0] is "v5" or "v5-labels" or "v5-factors")
        return CorpusWorkflow.RunBias(args);
    if (args.Length > 0 && args[0] == "v5-seed")
        return CorpusWorkflow.RunBiasSeed(args);
    if (args is ["factor-check", var input, var stop])
    {
        using var bounds=new RunBudget(160,stop);
        CorpusWorkflow.FactorChecks(bounds);
        CorpusWorkflow.SourceGradientChecks(bounds);
        CorpusWorkflow.CheckFactorInputs(input,bounds);
        return 0;
    }
    if (args.Length > 0 && args[0] == "label-inventory")
        return CorpusWorkflow.LabelInventory(args);
    if (args is ["learning-check", var learningCancel])
    {
        using var learning = new RunBudget(30, learningCancel);
        CorpusWorkflow.LearningAbilityChecks(learning);
        return 0;
    }
    if (args.Length > 0 && args[0] == "label-audit")
        return CorpusWorkflow.LabelAudit(args);
    if (args.Length > 0 && args[0] == "factor-audit")
        return CorpusWorkflow.FactorAudit(args);
    if (args.Length > 0 && args[0] == "epoch-performance")
        return CorpusWorkflow.EpochPerformance(args);
    if (args.Length > 0 && args[0] == "v5-finish")
        return CorpusWorkflow.FinishBias(args);
    if (args.Length > 0 && args[0] == "v5-audit")
        return CorpusWorkflow.AuditBias(args);
    if (args.Length > 0 && args[0] is "v5-position" or "v5-consistency" or "v5-gated")
        return CorpusWorkflow.RunPosition(args);
    if (args is ["consistency-gpu", var cancel])
    {
        using var test = new RunBudget(120, cancel);
        CorpusWorkflow.ConsistencyChecks(test, true);
        return 0;
    }
    if (args.Length > 0 && args[0] == "position-audit")
        return CorpusWorkflow.AuditPosition(args);
    if (args.Length > 0 && args[0] is "consistency-audit" or "gated-audit")
        return CorpusWorkflow.AuditConsistency(args);
    if (args.Length > 0 && args[0] is "consistency-replay" or "semantic-replay")
        return CorpusWorkflow.ReplayConsistency(args);
    if (args.Length > 0 && args[0] == "semantic-compare")
        return CorpusWorkflow.CompareSemantics(args);
    if (args.Length > 0 && args[0] == "compare")
        return CorpusWorkflow.CompareBias(args);
    if (args.Length > 0 && args[0] is "offset" or "snli-orders")
        return CorpusWorkflow.MeasureOffset(args);
    if (args is ["check", var receipt])
    {
        using var tiny = new RunBudget(30, null);
        CorpusWorkflow.CheckCacheProbe();
        CorpusWorkflow.CleanChecks(tiny);
        CorpusWorkflow.BooleanChecks(tiny);
        CorpusWorkflow.ComparisonChecks(tiny);
        CorpusWorkflow.OffsetChecks(tiny);
        BiasRows.Check(tiny);
        BiasSchedule.Check(tiny);
        BiasTrainingPairs.Check(tiny);
        CorpusWorkflow.FinishChecks(tiny);
        CorpusWorkflow.OrderChecks(tiny);
        CorpusWorkflow.PositionChecks(tiny);
        CorpusWorkflow.PositionBatchChecks(tiny);
        CorpusWorkflow.ConsistencyChecks(tiny, false);
        CorpusWorkflow.LabelMatrixChecks(tiny);
        CorpusWorkflow.LabelStudyChecks(tiny);
        CorpusWorkflow.LearningAbilityChecks(tiny);
        CorpusWorkflow.FactorChecks(tiny);
        CorpusWorkflow.SourceGradientChecks(tiny);
        CorpusWorkflow.DiagnosticChecks(receipt, tiny);
        return 0;
    }
    if (args.Length is not (11 or 12) || args[0] is not ("evaluate" or "boolean") ||
        !int.TryParse(args[9], out int seconds) || seconds is < 1 or > 3600)
        throw new ArgumentException("evaluate|boolean plan plan-sha trainer checkpoint-dir cursor-sha unicode-audit audit-sha report seconds cancel-file [gpu-uuid]");
    using var budget = new RunBudget(seconds, args[10]);
    CorpusWorkflow.CleanDevelopment(args[1], args[2], args[3], args[4], args[5], args[6], args[7], args[8], budget,
        args[0] == "boolean", args.Length == 12 ? args[11] : null);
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
