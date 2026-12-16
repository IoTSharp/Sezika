using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal static partial class CorpusWorkflow
{
    internal static void BooleanChecks(RunBudget budget)
    {
        int count = 0;
        void Check(bool ok)
        {
            budget.Check();
            if (!ok) throw new InvalidDataException($"Boolean diagnostics check failed at {count + 1}.");
            count++;
        }
        void Reject(Action action)
        {
            budget.Check();
            try { action(); }
            catch (InvalidDataException) { count++; return; }
            throw new InvalidDataException("Invalid Boolean diagnostic input was accepted.");
        }

        var yes = new TrainingRow("p", Data.Hash("family"), "s", "development", "en",
            MarkerQuestionType.Boolean, "state", "question", [new("false", "No"), new("true", "Yes")],
            [0f, 1f], Data.Hash("source"), 1);
        var no = yes with { RecordId = "n", Target = [1f, 0f] };
        static FullEncoderPrediction Perfect(TrainingRow r) => new(0, r.Target);
        BooleanPrediction Score(TrainingRow r, float p) => ObserveBoolean(r,
            _ => new(-Math.Log(r.Target[1] == 1 ? p : 1 - p), [1 - p, p]), budget);

        // Tiny first. Missing classes make rank comparison and balanced accuracy undefined.
        var one = MeasureBoolean([Score(yes, .75f)], budget);
        Check(one.RocAuc is null && one.AveragePrecision is null && one.BalancedAccuracy is null &&
              one.Mcc is null && one.SingleClass && one.TruePositive == 1);
        var good = BooleanDevelopment([yes, no], Perfect, budget);
        Check(good.Metrics is { Rows: 2, BalancedAccuracy: 1, Precision: 1, Recall: 1, Specificity: 1,
            Mcc: 1, F1: 1, RocAuc: 1, AveragePrecision: 1, Brier: 0, Ece10: 0, Saturated: 2,
            MeanAbsoluteFiniteMargin: null });
        Check(good.PairsCorrect == 6 && good.PairsReversed == 0 && good.PairsFlipped == 6);
        Check(good.Predictions.All(x => x.LogitMargin is null && x.RecordSha256.Length == 64));
        var bad = BooleanDevelopment([no, yes], r => new(Math.Log(4), r.Target[1] == 1
            ? [.75f, .25f] : [.25f, .75f]), budget);
        Check(good.SampleSha256 == bad.SampleSha256 && bad.PairsReversed == 6 && bad.PairsCorrect == 0);
        Check(bad.Metrics is { FalsePositive: 1, FalseNegative: 1, BalancedAccuracy: 0, Mcc: -1,
            RocAuc: 0, AveragePrecision: .5, Brier: .5625, Ece10: .75 });
        Check(bad.Predictions[0].LogitMargin == Math.Log(3) && bad.Predictions[1].LogitMargin < 0);
        var tied = MeasureBoolean([Score(yes, .5f), Score(no, .5f)], budget);
        Check(tied is { Ties: 2, TiesOnPositive: 1, SingleClass: false, Precision: null, BalancedAccuracy: 0,
            Mcc: null, RocAuc: .5, AveragePrecision: .5, Brier: .25, Ece10: 0 });
        var mixed = MeasureBoolean([Score(yes, .75f), Score(no, .75f), Score(no, .25f)], budget);
        Check(mixed is { RocAuc: .75, AveragePrecision: .5, BalancedAccuracy: .75, Mcc: .5 });
        var collapse = MeasureBoolean([Score(no, .625f), Score(yes, .875f)], budget);
        Check(collapse is { SingleClass: true, RocAuc: 1, AveragePrecision: 1, Mcc: null, BalancedAccuracy: .5 });
        Reject(() => BooleanDevelopment([], Perfect, budget));
        Reject(() => BooleanDevelopment([yes, yes], Perfect, budget));
        Reject(() => BooleanTruth(yes with { Split = "train" }));
        Reject(() => BooleanTruth(yes with { Target = [.5f, .5f] }));
        Reject(() => BooleanTruth(yes with { Candidates = [new("true", "Yes"), new("false", "No")] }));
        Reject(() => ObserveBoolean(no, _ => new(0, [float.NaN, 0]), budget));
        Reject(() => ObserveBoolean(no, _ => new(double.PositiveInfinity, [1, 0]), budget));
        Console.WriteLine($"PASS synthetic Boolean checks={count}, real checkpoint=NOT_RUN");
    }
}
