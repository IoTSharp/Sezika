using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record BooleanPrediction(string RecordSha256, bool Truth, bool? Prediction,
    float PFalse, float PTrue, double? LogitMargin, double CrossEntropy);

internal sealed record BooleanMetrics(int Rows, int Positives, int Negatives, int TruePositive, int TrueNegative,
    int FalsePositive, int FalseNegative, int Ties, int TiesOnPositive, bool SingleClass,
    double TruePredictionRate, double FalsePredictionRate, double? Precision, double? Recall,
    double? Specificity, double? BalancedAccuracy, double? F1, double? Mcc, double? RocAuc,
    double? AveragePrecision, double Brier, double Ece10, double CrossEntropy, int Saturated,
    double? MeanAbsoluteFiniteMargin);

internal sealed record ContrastPair(string Task, string Language, BooleanPrediction Positive, BooleanPrediction Negative);

internal sealed record BooleanDiagnostics(string SampleSha256, BooleanMetrics Metrics, BooleanPrediction[] Predictions,
    ContrastPair[] Pairs, int PairsCorrect, int PairsReversed, int PairsFlipped);

internal static partial class CorpusWorkflow
{
    private const int BoolQRows = 913;
    private const string BoolQSource = "google/boolq";

    // The pinned 17-source snapshot has no excluded BoolQ development rows before state filtering.
    // Reading through EOF verifies the selected shards independently of any training cursor.
    internal static TrainingRow[] LoadBoolQ(Corpus corpus, HashSet<string> keys, RunBudget budget)
    {
        var selected = new List<TrainingRow>(BoolQRows);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int positives = 0;
        foreach (var (row, source, excluded) in corpus.Rows(budget, BoolQSource, "development"))
        {
            budget.Check();
            if (ids.Count >= BoolQRows || source != BoolQSource || row.Source?.Dataset != source ||
                excluded || !ids.Add(row.RecordId))
                throw new InvalidDataException("Unexpected BoolQ source, exclusion, count or duplicate.");
            if (BooleanTruth(row)) positives++;
            if (!keys.Contains(StateKey(row.State))) selected.Add(row);
            if (ids.Count % 256 == 0) Console.WriteLine($"BoolQ read={ids.Count}/{BoolQRows}");
        }
        if (ids.Count != BoolQRows || positives != 544 || selected.Count == 0)
            throw new InvalidDataException("Expected 544 positive and 369 negative BoolQ development rows before filtering.");
        Console.WriteLine($"BoolQ development eligible={selected.Count}/{BoolQRows}, overlap={ids.Count - selected.Count}");
        return selected.ToArray();
    }

    private static bool BooleanTruth(TrainingRow row)
    {
        Corpus.Validate(row);
        if (row.Split != "development" || row.Type != MarkerQuestionType.Boolean ||
            row.Target is not ([0f, 1f] or [1f, 0f]))
            throw new InvalidDataException("Expected hard-label Boolean development data.");
        return row.Target[1] == 1;
    }

    private static BooleanPrediction ObserveBoolean(TrainingRow row, Func<TrainingRow, FullEncoderPrediction> predict,
        RunBudget budget)
    {
        budget.Check();
        bool truth = BooleanTruth(row);
        var result = predict(row);
        budget.Check();
        int decision = UniqueMaximum(result.Probabilities, 2);
        if (!double.IsFinite(result.Loss) || result.Loss < 0)
            throw new InvalidDataException("Invalid Boolean loss.");
        float p = result.Probabilities[1], q = result.Probabilities[0];
        // Softmax log odds recover z(true) - z(false) at the precision of the returned probabilities.
        // Do not replace a rounded-to-zero probability with a made-up finite logit.
        return new(Data.Hash(row.RecordId), truth, decision < 0 ? null : decision == 1, q, p,
            p == 0 || q == 0 ? null : Math.Log((double)p / q), result.Loss);
    }

    private static BooleanMetrics MeasureBoolean(BooleanPrediction[] predictions, RunBudget budget)
    {
        int n = predictions.Length;
        if (n is < 1 or > BoolQRows) throw new InvalidDataException("Boolean diagnostic bound.");
        int tp = 0, tn = 0, fp = 0, fn = 0, ties = 0, tiedPositive = 0, saturated = 0;
        double brier = 0, loss = 0, margin = 0;
        // Binary ECE over P(true), ten equal width bins [i/10, (i+1)/10), including 1 in the last bin.
        var binErrors = new double[10];
        foreach (var item in predictions)
        {
            budget.Check();
            if (item.Prediction is null) { ties++; if (item.Truth) tiedPositive++; }
            else if (item.Prediction.Value) { if (item.Truth) tp++; else fp++; }
            else { if (item.Truth) fn++; else tn++; }
            double p = item.PTrue, error = p - (item.Truth ? 1 : 0);
            binErrors[Math.Min(9, (int)(10 * p))] += error;
            brier += error * error;
            loss += item.CrossEntropy;
            if (item.LogitMargin is double finite) margin += Math.Abs(finite);
            else saturated++;
        }
        // Ties are abstentions, never correct. Recall denominators include the abstentions.
        // Binary MCC requires a complete 2x2 table with non-degenerate marginals.
        int positive = tp + fn + tiedPositive, negative = n - positive;
        int predictedTrue = tp + fp, predictedFalse = tn + fn;
        double? precision = predictedTrue == 0 ? null : (double)tp / predictedTrue;
        double? recall = positive == 0 ? null : (double)tp / positive;
        double? specificity = negative == 0 ? null : (double)tn / negative;
        double? f1 = positive + predictedTrue == 0 ? null : 2d * tp / (positive + predictedTrue);
        double denominator = Math.Sqrt((double)predictedTrue * predictedFalse * positive * negative);
        double? mcc = ties > 0 || denominator == 0 ? null : (tp * tn - fp * fn) / denominator;
        double? auc = null, ap = null;
        if (positive > 0 && negative > 0)
        {
            // Process equal scores as a block. Each tied positive-negative pair contributes half
            // a win to ROC-AUC. AP is the stepwise precision integral, not trapezoidal PR area.
            int seenPos = 0, seenNeg = 0;
            double wins = 0, precisionSum = 0;
            foreach (var group in predictions.GroupBy(x => x.PTrue).OrderByDescending(g => g.Key))
            {
                budget.Check();
                int pos = group.Count(x => x.Truth), neg = group.Count() - pos;
                wins += neg * (seenPos + 0.5 * pos);
                seenPos += pos;
                seenNeg += neg;
                precisionSum += pos * (double)seenPos / (seenPos + seenNeg);
            }
            auc = wins / (positive * negative);
            ap = precisionSum / positive;
        }
        return new(n, positive, negative, tp, tn, fp, fn, ties, tiedPositive,
            predictedTrue == n || predictedFalse == n, (double)predictedTrue / n, (double)predictedFalse / n,
            precision, recall, specificity, (recall + specificity) / 2, f1, mcc, auc, ap,
            brier / n, binErrors.Sum(x => Math.Abs(x)) / n, loss / n, saturated,
            saturated == n ? null : margin / (n - saturated));
    }

    // Authored, fixed contrast probes only. They never join the corpus or the BoolQ metric denominator.
    internal static (string Task, string Language, TrainingRow Positive, TrainingRow Negative)[] ProbeRows(RunBudget budget)
    {
        (string, string, TrainingRow, TrainingRow) Pair(string task, string language, string state, string question,
            string oppositeState, string oppositeQuestion)
        {
            budget.Check();
            var family = Data.Hash("contrast-v1\n" + task + "\n" + language);
            TrainingRow Row(string context, string prompt, bool truth)
            {
                var id = Data.Hash(family + "\n" + context + "\n" + prompt);
                return new TrainingRow(id, family, StateKey(context), "development", language,
                    MarkerQuestionType.Boolean, context, prompt,
                    [new("false", language == "zh" ? "否" : "No"), new("true", language == "zh" ? "是" : "Yes")],
                    truth ? [0f, 1f] : [1f, 0f], id, truth ? 1 : 2);
            }
            return (task, language, Row(state, question, true), Row(oppositeState, oppositeQuestion, false));
        }
        return [
            Pair("threshold", "zh", "水温为32摄氏度。", "水温是否高于30摄氏度？",
                "水温为28摄氏度。", "水温是否高于30摄氏度？"),
            Pair("threshold", "en", "The water is at 32 degrees Celsius.", "Is the water above 30 degrees Celsius?",
                "The water is at 28 degrees Celsius.", "Is the water above 30 degrees Celsius?"),
            Pair("negation", "zh", "阅览室今天开放。", "阅览室今天开放吗？",
                "阅览室今天开放。", "阅览室今天不开放吗？"),
            Pair("negation", "en", "The reading room is open today.", "Is the reading room open today?",
                "The reading room is open today.", "Is the reading room closed today?"),
            Pair("conjunction", "zh", "甲和乙均已签到。", "甲和乙是否都已签到？",
                "甲已签到，乙尚未签到。", "甲和乙是否都已签到？"),
            Pair("temporal", "en", "On Monday the door opened at 08:00 and closed at 17:00.",
                "Did the door open before it closed on Monday?",
                "On Monday the door opened at 08:00 and closed at 17:00.",
                "Did the door open after it closed on Monday?")
        ];
    }

    private static ContrastPair[] ContrastProbes(Func<TrainingRow, FullEncoderPrediction> predict, RunBudget budget) =>
        ProbeRows(budget).Select(pair => new ContrastPair(pair.Task, pair.Language,
            ObserveBoolean(pair.Positive, predict, budget), ObserveBoolean(pair.Negative, predict, budget))).ToArray();

    internal static BooleanDiagnostics BooleanDevelopment(TrainingRow[] rows,
        Func<TrainingRow, FullEncoderPrediction> predict, RunBudget budget)
    {
        budget.Check();
        if (rows.Length is < 1 or > BoolQRows ||
            rows.Select(r => r.RecordId).Distinct(StringComparer.Ordinal).Count() != rows.Length)
            throw new InvalidDataException("Missing or duplicate Boolean diagnostic identities.");
        var predictions = new BooleanPrediction[rows.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            predictions[i] = ObserveBoolean(rows[i], predict, budget);
            if (i == 0 || (i + 1) % 64 == 0 || i + 1 == rows.Length)
                Console.WriteLine($"Boolean development forward={i + 1}/{rows.Length}");
        }
        var fingerprint = Data.Hash("boolq-development-v1\n" + string.Join("\n",
            predictions.Select(p => p.RecordSha256 + (p.Truth ? "=1" : "=0")).Order(StringComparer.Ordinal)));
        var metrics = MeasureBoolean(predictions, budget);
        var pairs = ContrastProbes(predict, budget);
        int correct = pairs.Count(x => x.Positive.Prediction == true && x.Negative.Prediction == false);
        int reversed = pairs.Count(x => x.Positive.Prediction == false && x.Negative.Prediction == true);
        return new(fingerprint, metrics, predictions, pairs, correct, reversed, correct + reversed);
    }
}
