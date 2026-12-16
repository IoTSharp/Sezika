using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

// Position histograms include a final tie bucket. Target-position denominators
// include all forwards, so a tie never earns credit or shrinks the sample.
internal sealed record PositionMetrics(int Rows, int Families, int Forwards, string SampleSha256,
    DiagnosticGroup Original, int[] OriginalPositions, int[] AllPositions, int[] CorrectByOrder,
    int[] CorrectByTargetPosition, int[] TotalByTargetPosition, int OneIdentity, int OnePosition,
    int OneIdentityCorrect, int MeanCorrect, int MeanTies, double FamilyMacroAccuracy);

internal static partial class CorpusWorkflow
{
    private static PositionMetrics ScorePositions(TrainingRow[] cohort,
        Func<TrainingRow, FullEncoderPrediction> predict, RunBudget budget)
    {
        const string source = "stanfordnlp/snli";
        budget.Check();
        if (cohort.Length is < 1 or > 128 || Orders.Length != 6)
            throw new InvalidDataException("Expected 1..128 SNLI rows and six orders.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in cohort)
        {
            budget.Check();
            Corpus.Validate(row);
            if (row is not { Split: "development", Source.Dataset: source, Type: MarkerQuestionType.Choice,
                    Candidates.Length: 3 } || UniqueMaximum(row.Target, 3) < 0 || !seen.Add(row.RecordId))
                throw new InvalidDataException("Unexpected SNLI development row, label or repeated ID.");
        }

        var observations = new List<Observation>(cohort.Length);
        var families = new Dictionary<string, (int Hits, int Forwards)>(StringComparer.Ordinal);
        int[] initial = new int[4], all = new int[4], correct = new int[6], hits = new int[3], totals = new int[3];
        int samePosition = 0, sameIdentity = 0, stableCorrect = 0, meanCorrect = 0, meanTies = 0;
        foreach (var row in cohort)
        {
            budget.Check();
            int truth = UniqueMaximum(row.Target, 3);
            string answer = row.Candidates[truth].Id;
            var scores = new FullEncoderPrediction[6];
            var variants = new TrainingRow[6];
            for (int i = 0; i < Orders.Length; i++)
            {
                budget.Check();
                var order = Orders[i];
                variants[i] = row with
                {
                    Candidates = order.Select(j => row.Candidates[j]).ToArray(),
                    Target = order.Select(j => row.Target[j]).ToArray()
                };
                var result = predict(variants[i]);
                if (!double.IsFinite(result.Loss) || result.Loss < 0)
                    throw new InvalidDataException("Invalid SNLI prediction loss.");
                _ = UniqueMaximum(result.Probabilities, 3);
                scores[i] = new(result.Loss, result.Probabilities.ToArray());
            }
            observations.Add(new(new(source, row, Data.Hash(row.RecordId)), scores[0], scores[1]));
            var (positions, identities, mean) = ResolveOrders(scores.Select(s => s.Probabilities).ToArray(), budget);
            initial[positions[0] < 0 ? 3 : positions[0]]++;
            var family = families.GetValueOrDefault(row.Family);
            for (int i = 0; i < Orders.Length; i++)
            {
                budget.Check();
                var variant = variants[i];
                int target = Array.FindIndex(variant.Candidates, candidate => candidate.Id == answer);
                if (target < 0 || UniqueMaximum(variant.Target, 3) != target)
                    throw new InvalidDataException("SNLI target changed semantic identity.");
                totals[target]++;
                family.Forwards++;
                int guess = positions[i];
                all[guess < 0 ? 3 : guess]++;
                if (guess < 0) continue;
                string chosen = variant.Candidates[guess].Id;
                if (chosen != row.Candidates[identities[i]].Id)
                    throw new InvalidDataException("SNLI prediction changed semantic identity during remapping.");
                if (chosen != answer) continue;
                correct[i]++;
                hits[target]++;
                family.Hits++;
            }
            families[row.Family] = family;
            if (positions[0] >= 0 && positions.All(p => p == positions[0])) samePosition++;
            if (identities[0] >= 0 && identities.All(id => id == identities[0]))
            {
                sameIdentity++;
                if (identities[0] == truth) stableCorrect++;
            }
            if (mean == truth) meanCorrect++;
            if (mean < 0) meanTies++;
            if (observations.Count == 1 || observations.Count % 16 == 0 || observations.Count == cohort.Length)
                Console.WriteLine($"SNLI six orders={observations.Count}/{cohort.Length}");
        }
        budget.Check();
        var original = Summarize(source, "Choice", null, observations, budget);
        int forwards = cohort.Length * 6;
        if (original.Families != families.Count || original.TopMatches != correct[0] ||
            initial.Sum() != cohort.Length || all.Sum() != forwards || totals.Any(t => t != 2 * cohort.Length) ||
            hits.Sum() != correct.Sum() || families.Values.Sum(f => f.Hits) != hits.Sum())
            throw new InvalidDataException("Inconsistent SNLI position or family denominators.");
        double macro = families.Values.Average(f => (double)f.Hits / f.Forwards);
        return new(cohort.Length, families.Count, forwards, Data.Hash(string.Join("\n", cohort.Select(r => r.RecordId))),
            original, initial, all, correct, hits, totals, sameIdentity, samePosition, stableCorrect,
            meanCorrect, meanTies, macro);
    }

    internal static void PositionChecks(RunBudget budget)
    {
        budget.Check();
        var row = new TrainingRow("tiny-1", Data.Hash("family-a"), "state-id", "development", "en",
            MarkerQuestionType.Choice, "state", "question",
            [new("z", "first"), new("a", "second"), new("m", "third")], [0f, 1f, 0f], Data.Hash("line"), 1)
        {
            Source = new("stanfordnlp/snli", "tiny", "fixture", Data.Hash("file"), "development", 1)
        };
        static FullEncoderPrediction Last(TrainingRow _) => new(2, [0f, 0f, 1f]);
        var fixedPosition = ScorePositions([row], Last, budget);
        if (fixedPosition.OnePosition != 1 || fixedPosition.OneIdentity != 0 || fixedPosition.MeanTies != 1 ||
            !fixedPosition.CorrectByTargetPosition.SequenceEqual([0, 0, 2]) ||
            !fixedPosition.TotalByTargetPosition.SequenceEqual([2, 2, 2]) ||
            !fixedPosition.AllPositions.SequenceEqual([0, 0, 6, 0]) || fixedPosition.Original.ChangedCandidate != 1)
            throw new InvalidDataException("Fixed-position bias went undetected.");
        var other = row with { RecordId = "tiny-3", Family = Data.Hash("family-b"), Target = [1f, 0f, 0f] };
        var stable = ScorePositions([row, row with { RecordId = "tiny-2" }, other],
            r => new(1, r.Candidates.Select(c => c.Id == "a" ? 1f : 0f).ToArray()), budget);
        if (stable.OneIdentity != 3 || stable.OneIdentityCorrect != 2 || stable.OnePosition != 0 ||
            stable.MeanCorrect != 2 || stable.Families != 2 || stable.FamilyMacroAccuracy != .5 ||
            !stable.CorrectByTargetPosition.SequenceEqual([4, 4, 4]) || stable.CorrectByOrder.Any(x => x != 2))
            throw new InvalidDataException("Semantic ID, position hit or family weighting mismatch.");
        var ties = ScorePositions([row], _ => new(1, [.5f, .5f, 0f]), budget);
        if (ties.AllPositions[3] != 6 || ties.OneIdentity != 0 || ties.OnePosition != 0 ||
            ties.CorrectByTargetPosition.Sum() != 0 || ties.TotalByTargetPosition.Sum() != 6)
            throw new InvalidDataException("Tied predictions affected correctness or denominator.");
        void Reject(TrainingRow[] rows)
        {
            budget.Check();
            try { ScorePositions(rows, Last, budget); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Invalid SNLI cohort accepted.");
        }
        Reject([]);
        Reject([row, row]);
        Reject([row with { Split = "train" }]);
        Reject([row with { Target = [.5f, .5f, 0f] }]);
        Reject([row with { Candidates = [row.Candidates[0], row.Candidates[0], row.Candidates[2]] }]);
        Console.WriteLine("PASS SNLI positions, stable IDs, family weighting, ties and invalid cohorts.");
    }
}
