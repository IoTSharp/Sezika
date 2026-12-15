using Sezika;

namespace Sezika.RepositoryTrainer;

internal sealed record OpenSetScore(int Matches, int KnownMatches, int KnownFalseRejects, int UnknownRejected,
    int Ties, int UnknownTies, double Brier, double? RejectAuRoc);

internal sealed record OpenSetGroup(string Source, string Language, int Rows, int Families, bool HasReject,
    int KnownRows, int UnknownRows, int FirstCandidateMatches, int FirstCandidatePredictions,
    int ComparableRotations, int ChangedCandidate, double MeanRotationTotalVariation,
    OpenSetScore Original, OpenSetScore Rotated, OpenSetScore MeanProbability);

internal static class OpenSetMetrics
{
    private const string Reject = "reject";

    // Each call returns n values in presentation order. The CUDA trainer currently
    // exposes probabilities, while a raw classifier head can supply logits.
    internal static OpenSetGroup[] Evaluate(TrainingRow[] rows, Func<TrainingRow, bool, float[]> predict,
        RunBudget budget) => Measure(rows, predict, true, budget);

    internal static OpenSetGroup[] EvaluateProbabilities(TrainingRow[] rows,
        Func<TrainingRow, bool, float[]> predict, RunBudget budget) => Measure(rows, predict, false, budget);

    private static double[] Distribution(float[] values, int n, bool logits)
    {
        if (values.Length != n || values.Any(v => !float.IsFinite(v)))
            throw new InvalidDataException("Open-set prediction length or value invalid.");
        if (!logits)
        {
            if (values.Any(v => v is < 0 or > 1) || Math.Abs(values.Sum(v => (double)v) - 1) > 2e-5)
                throw new InvalidDataException("Open-set probability simplex invalid.");
            return values.Select(v => (double)v).ToArray();
        }

        double maximum = values.Max();
        var weights = values.Select(v => Math.Exp(v - maximum)).ToArray();
        var sum = weights.Sum();
        return weights.Select(w => w / sum).ToArray();
    }

    private static OpenSetGroup[] Measure(TrainingRow[] rows, Func<TrainingRow, bool, float[]> predict,
        bool logits, RunBudget budget)
    {
        if (rows.Length is < 1 or > 8192) throw new InvalidDataException("Open-set evaluation requires 1..8192 rows.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var groups = new Dictionary<(string Source, string Language), Group>();
        foreach (var row in rows)
        {
            budget.Check();
            Corpus.Validate(row);
            var source = row.Source?.Dataset;
            if (row.Split != "development" || row.Type != MarkerQuestionType.Choice ||
                string.IsNullOrWhiteSpace(source) || !ids.Add(row.RecordId) || row.Target.Any(x => x is not (0 or 1)))
                throw new InvalidDataException("Expected unique, sourced one-hot Choice development rows.");
            var candidates = row.Candidates.ToArray();
            var truth = Array.IndexOf(row.Target, 1f);
            var reject = Array.FindIndex(candidates, c => c.Id == Reject);
            var language = row.Language;
            if (string.IsNullOrWhiteSpace(language)) throw new InvalidDataException("Missing evaluation language.");
            if (reject >= 0)
            {
                if (row.RecordId.IndexOf('-') != 2 || row.RecordId.Length <= 3)
                    throw new InvalidDataException("Expected two-letter language prefix on open-set records.");
                language = row.RecordId[..2];
                if (language.Any(ch => ch is < 'a' or > 'z') ||
                    !(row.Language == language || row.Language.StartsWith(language + "-", StringComparison.Ordinal) ||
                      row.Language.StartsWith(language + "_", StringComparison.Ordinal)))
                    throw new InvalidDataException("Language differs from open-set record prefix.");
            }
            if (!groups.TryGetValue((source, language), out var group))
            {
                if (groups.Count >= 128) throw new InvalidDataException("Open-set group limit exceeded.");
                groups.Add((source, language), group = new Group(source, language, reject >= 0));
            }

            double[] Read(bool shifted)
            {
                budget.Check();
                var result = Distribution(predict(row, shifted), candidates.Length, logits);
                budget.Check();
                if (!row.Candidates.SequenceEqual(candidates))
                    throw new InvalidDataException("Predictor modified candidate identities.");
                return result;
            }
            var original = Read(false);
            var rotated = Read(true);
            // Workflow.Sequence verifies left rotation of each candidate ID.
            // Restore the original positions before comparing or averaging.
            var aligned = rotated.TakeLast(1).Concat(rotated.SkipLast(1)).ToArray();
            group.Add(row.Family, truth, reject, original, aligned);
            if (ids.Count % 32 == 0 || ids.Count == rows.Length)
                Console.WriteLine($"open-set development={ids.Count}/{rows.Length},forwards={ids.Count * 2}");
        }
        return groups.OrderBy(k => k.Key.Source, StringComparer.Ordinal)
            .ThenBy(k => k.Key.Language, StringComparer.Ordinal).Select(k => k.Value.Finish(budget)).ToArray();
    }

    private sealed class Group(string source, string language, bool hasReject)
    {
        private readonly HashSet<string> _families = new(StringComparer.Ordinal);
        private readonly Score _original = new(), _rotated = new(), _mean = new();
        private int _rows, _unknown, _firstMatches, _firstPredictions, _comparable, _changed;
        private double _variation;

        internal void Add(string family, int truth, int reject, double[] original, double[] aligned)
        {
            if (hasReject != (reject >= 0)) throw new InvalidDataException("Mixed open and closed decision spaces.");
            _rows++;
            _families.Add(family);
            if (truth == reject) _unknown++;
            if (truth == 0) _firstMatches++;
            var a = _original.Add(truth, reject, original);
            var b = _rotated.Add(truth, reject, aligned);
            if (a == 0) _firstPredictions++;
            if (a >= 0 && b >= 0)
            {
                _comparable++;
                if (a != b) _changed++;
            }
            _variation += original.Zip(aligned, (p, q) => Math.Abs(p - q)).Sum() / 2;
            _mean.Add(truth, reject, original.Zip(aligned, (p, q) => (p + q) / 2).ToArray());
        }

        internal OpenSetGroup Finish(RunBudget budget)
        {
            budget.Check();
            return new(source, language, _rows, _families.Count, hasReject, _rows - _unknown, _unknown, _firstMatches,
                _firstPredictions, _comparable, _changed, _variation / _rows, _original.Finish(_rows, budget),
                _rotated.Finish(_rows, budget), _mean.Finish(_rows, budget));
        }
    }

    private sealed class Score
    {
        private readonly List<(double Probability, bool Unknown)> _rejectScores = [];
        private int _knownMatches, _falseRejects, _unknownRejected, _ties, _unknownTies;
        private double _brier;

        internal int Add(int truth, int reject, double[] values)
        {
            var unknown = truth == reject;
            var maximum = values.Max();
            var guess = values.Count(v => v == maximum) == 1 ? Array.IndexOf(values, maximum) : -1;
            if (guess < 0)
            {
                _ties++;
                if (unknown) _unknownTies++;
            }
            else if (guess == reject)
            {
                if (unknown) _unknownRejected++;
                else _falseRejects++;
            }
            else if (guess == truth) _knownMatches++;
            // Multiclass Brier is the sum of squared errors across all choices per row.
            _brier += values.Select((v, i) => i == truth ? (1 - v) * (1 - v) : v * v).Sum();
            if (reject >= 0) _rejectScores.Add((values[reject], unknown));
            return guess;
        }

        internal OpenSetScore Finish(int rows, RunBudget budget) =>
            new(_knownMatches + _unknownRejected, _knownMatches, _falseRejects, _unknownRejected,
                _ties, _unknownTies, _brier / rows, Area(budget));

        // P(score_unknown > score_known) + 1/2 P(equal). This is ranking only.
        private double? Area(RunBudget budget)
        {
            int known = 0, unknown = 0;
            double wins = 0;
            foreach (var tie in _rejectScores.GroupBy(s => s.Probability).OrderBy(g => g.Key))
            {
                budget.Check();
                int positive = tie.Count(s => s.Unknown), negative = tie.Count() - positive;
                wins += positive * (known + negative * 0.5);
                known += negative;
                unknown += positive;
            }
            return known == 0 || unknown == 0 ? null : wins / (known * unknown);
        }
    }

    internal static int SelfTest(RunBudget budget)
    {
        int checks = 0;
        void Require(bool pass)
        {
            budget.Check();
            if (!pass) throw new InvalidDataException($"Open-set check {checks + 1} failed.");
            checks++;
        }
        void Invalid(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { Require(true); return; }
            throw new InvalidDataException("Expected invalid evaluation input to fail.");
        }
        TrainingRow Example(string id, int truth) => new(id, Data.Hash(id), id, "development", id[..2],
            MarkerQuestionType.Choice, "test", "pick", [new("a", "one"), new(Reject, "none"), new("b", "two")],
            Enumerable.Range(0, 3).Select(i => i == truth ? 1f : 0f).ToArray(), Data.Hash("test"), 1)
            { Source = new("synthetic", null, "fixture", Data.Hash("fixture"), "dev", 1) };
        var known = Example("zh-1", 2);
        var unknown = Example("zh-2", 1);
        var tiny = Evaluate([known], (_, shift) => shift ? [0, 1000, -1000] : [-1000, 0, 1000], budget).Single();
        Require(tiny.Original.KnownMatches == 1 && tiny.Original.Brier == 0 && tiny.Original.RejectAuRoc is null);
        Require(tiny.Rotated.Matches == 1 && tiny.ChangedCandidate == 0 && tiny.MeanRotationTotalVariation == 0);
        var mixed = EvaluateProbabilities([known, unknown, Example("en-1", 0)],
            (row, shift) => shift ? [row.Target[1], row.Target[2], row.Target[0]] : row.Target, budget);
        Require(mixed.Length == 2 && mixed[0].Language == "en" && mixed[1].Language == "zh");
        Require(mixed[1].KnownRows == 1 && mixed[1].UnknownRows == 1 && mixed[1].Original.UnknownRejected == 1);
        Require(mixed[1].MeanProbability.Matches == 2 && mixed[1].MeanProbability.RejectAuRoc == 1);
        var bias = EvaluateProbabilities([known, unknown], (_, _) => [0, 1, 0], budget).Single();
        Require(bias.Original.KnownFalseRejects == 1 && bias.Original.RejectAuRoc == 0.5 && bias.Original.Brier == 1);
        Require(bias.ComparableRotations == 2 && bias.ChangedCandidate == 2 && bias.MeanRotationTotalVariation == 1);
        Require(bias.Rotated.KnownMatches == 1 && bias.Rotated.UnknownRejected == 0);
        Require(bias.MeanProbability.Ties == 2 && bias.MeanProbability.UnknownTies == 1 &&
            bias.MeanProbability.Matches == 0 && bias.MeanProbability.Brier == 0.5);
        var closed = known with { Candidates = [new("a", "one"), new("c", "three"), new("b", "two")] };
        var flat = EvaluateProbabilities([closed], (_, _) => [0.5f, 0.5f, 0], budget).Single();
        Require(!flat.HasReject && flat.Original.RejectAuRoc is null && flat.ComparableRotations == 0 &&
            flat.Original.KnownFalseRejects == 0 && flat.Original.Ties == 1);
        Invalid(() => EvaluateProbabilities([known], (_, _) => [0, 1, 1], budget));
        Invalid(() => Evaluate([known], (_, _) => [0, float.NaN, 1], budget));
        Invalid(() => Evaluate([known], (_, _) => [0, 1], budget));
        Invalid(() => Evaluate([known with { Split = "train" }], (_, _) => [0, 1, 0], budget));
        Invalid(() => Evaluate([known with { Target = [0.5f, 0.5f, 0] }], (_, _) => [0, 1, 0], budget));
        Invalid(() => Evaluate([known, known], (_, _) => [0, 1, 0], budget));
        return checks;
    }
}
