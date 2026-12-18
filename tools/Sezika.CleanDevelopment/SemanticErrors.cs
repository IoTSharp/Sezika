using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record SemanticItem(string RecordSha256, string FamilySha256, string CorrectLabel,
    string? StablePrediction, int Hits, int Ties, double CorrectMean, double StrongestWrongMean, double Margin);
internal sealed record SemanticSummary(string Key, int Rows, int Families, int Forwards, int Hits, int Ties,
    int StableCorrect, int StableWrong, int Unstable, double MeanMargin, double FamilyMacroAccuracy);
internal sealed record SemanticErrors(PositionMetrics Positions, SemanticSummary Overall, SemanticSummary[] ByLabel,
    SemanticSummary[] ByFamily, SemanticSummary[] ByMargin, SemanticItem[] Items);

internal static partial class CorpusWorkflow
{
    // These identifiers belong to the pinned SNLI conversion. No row text or raw record ID is exported.
    private static int SnliClass(TrainingCandidate candidate) => (candidate.Id, candidate.Text) switch
    {
        ("0", "Entailed") => 0,
        ("1", "Neutral") => 1,
        ("2", "Contradicted") => 2,
        _ => throw new InvalidDataException("Unexpected SNLI semantic ID or label.")
    };

    private static string MarginBand(double margin) => margin switch
    {
        <= -0.01 => "(-inf,-0.01]",
        < 0 => "(-0.01,0)",
        0 => "0",
        < 0.01 => "(0,0.01)",
        _ => "[0.01,+inf)"
    };

    private static SemanticErrors MeasureErrors(TrainingRow[] cohort,
        Func<TrainingRow, FullEncoderPrediction> predict, RunBudget budget,
        Action<TrainingRow, FullEncoderPrediction>? observe = null)
    {
        budget.Check();
        if (cohort.Length is < 1 or > 128) throw new InvalidDataException("Expected 1..128 development rows.");
        string[] labels = ["Entailed", "Neutral", "Contradicted"];
        var items = new SemanticItem[cohort.Length];
        var sums = new double[3];
        int forwards = 0, hits = 0, ties = 0, stable = -1;

        // ScorePositions owns validation, iteration order, progress and the sole six forwards per row.
        FullEncoderPrediction Observe(TrainingRow variant)
        {
            budget.Check();
            int row = forwards / 6, order = forwards % 6;
            if (row >= cohort.Length || variant.RecordId != cohort[row].RecordId ||
                !variant.Family.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Unexpected SNLI replay order or family hash.");
            int truth = SnliClass(variant.Candidates[UniqueMaximum(variant.Target, 3)]);
            if (order == 0)
            {
                Array.Clear(sums);
                hits = ties = 0;
            }
            var result = predict(variant);
            int guess = UniqueMaximum(result.Probabilities, 3);
            int chosen = guess < 0 ? -1 : SnliClass(variant.Candidates[guess]);
            if (chosen < 0) ties++;
            if (chosen == truth) hits++;
            if (order == 0) stable = chosen;
            else if (chosen != stable) stable = -1;
            for (int j = 0; j < 3; j++)
                sums[SnliClass(variant.Candidates[j])] += result.Probabilities[j];
            forwards++;
            if (order == 5)
            {
                // Find the strongest rival after averaging by ID, even when the winning rival changes.
                double correct = sums[truth] / 6;
                double wrong = Math.Max(sums[(truth + 1) % 3], sums[(truth + 2) % 3]) / 6;
                items[row] = new(Data.Hash(variant.RecordId), variant.Family, labels[truth],
                    stable < 0 ? null : labels[stable], hits, ties, correct, wrong, correct - wrong);
            }
            observe?.Invoke(variant, result);
            return result;
        }

        var positions = ScorePositions(cohort, Observe, budget);
        if (forwards != items.Length * 6) throw new InvalidDataException("Incomplete semantic replay.");
        SemanticSummary SummarizeItems(string key, SemanticItem[] group)
        {
            budget.Check();
            int correct = group.Count(r => r.StablePrediction == r.CorrectLabel);
            int unstable = group.Count(r => r.StablePrediction is null);
            var families = group.GroupBy(r => r.FamilySha256, StringComparer.Ordinal).ToArray();
            return new(key, group.Length, families.Length, group.Length * 6, group.Sum(r => r.Hits),
                group.Sum(r => r.Ties), correct, group.Length - correct - unstable, unstable,
                group.Average(r => r.Margin), families.Average(f => f.Average(r => r.Hits) / 6));
        }
        SemanticSummary[] By(Func<SemanticItem, string> selector) => items.GroupBy(selector, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => SummarizeItems(g.Key, g.ToArray())).ToArray();

        var all = SummarizeItems("all", items);
        if (all.Hits != positions.CorrectByOrder.Sum() || all.Ties != positions.AllPositions[3] ||
            all.StableCorrect != positions.OneIdentityCorrect || all.StableWrong + all.StableCorrect != positions.OneIdentity ||
            all.Families != positions.Families || Math.Abs(all.FamilyMacroAccuracy - positions.FamilyMacroAccuracy) > 1e-12)
            throw new InvalidDataException("Semantic aggregation differs from six-order scores.");
        return new(positions, all, By(r => r.CorrectLabel), By(r => r.FamilySha256), By(r => MarginBand(r.Margin)), items);
    }

    private static void CheckSemanticErrors(RunBudget budget)
    {
        budget.Check();
        var first = new TrainingRow("tiny-a", Data.Hash("family-a"), "state-id", "development", "en",
            MarkerQuestionType.Choice, "state", "question",
            [new("2", "Contradicted"), new("0", "Entailed"), new("1", "Neutral")],
            [0f, 1f, 0f], Data.Hash("line"), 1)
        {
            Source = new(SnliSource, "tiny", "fixture", Data.Hash("file"), "development", 1)
        };
        int calls = 0, observed = 0;
        FullEncoderPrediction Predict(TrainingRow row)
        {
            calls++;
            if (row.RecordId == "tiny-c") return new(1, [.5f, .5f, 0f]);
            return new(1, row.Candidates.Select(c => c.Id == "0" ? .75f : .125f).ToArray());
        }
        var single = MeasureErrors([first], Predict, budget, (row, result) =>
        {
            if (++observed != calls || row.Candidates[UniqueMaximum(result.Probabilities, 3)].Id != "0")
                throw new InvalidDataException("Unexpected six-order observer input.");
        });
        if (calls != 6 || observed != 6 || single.Items[0] is not { CorrectLabel: "Entailed", StablePrediction: "Entailed",
                Hits: 6, Margin: .625 } || single.Items[0].RecordSha256 != Data.Hash(first.RecordId))
            throw new InvalidDataException("Incorrect semantic remapping or forward count.");
        var mixed = MeasureErrors([first, first with { RecordId = "tiny-b", Target = [1f, 0f, 0f] },
            first with { RecordId = "tiny-c", Family = Data.Hash("family-b"), Target = [0f, 0f, 1f] }], Predict, budget);
        if (calls != 24 || mixed.Overall is not { Hits: 6, Ties: 6, StableCorrect: 1, StableWrong: 1,
                Unstable: 1, FamilyMacroAccuracy: .25 } || mixed.ByLabel.Length != 3 || mixed.ByFamily.Length != 2 ||
            mixed.ByMargin.Length != 3 || mixed.ByLabel.Single(g => g.Key == "Contradicted").StableWrong != 1 ||
            mixed.Items[1].Margin != -.625 || mixed.Items[2].Margin != 0 || mixed.Items[2].StablePrediction != null ||
            MarginBand(-.01) == MarginBand(-.009) || MarginBand(.01) == MarginBand(.009))
            throw new InvalidDataException("Semantic groups, ties, margins or family weights differ.");
        var switched = MeasureErrors([first, first with { RecordId = "tiny-b", Target = [1f, 0f, 0f] },
            first with { RecordId = "tiny-c", Family = Data.Hash("family-b"), Target = [0f, 0f, 1f] }],
            r => new(1, r.Candidates.Select(c => c.Id=="2" ? .75f : .125f).ToArray()), budget);
        var pair = PairSemantics("a","b","tiny",mixed,switched,budget);
        if (pair is not {FromCorrect.ToWrong:1, FromWrong.ToCorrect:1, FromUnstable.ToWrong:1,
                ImprovedRows:1, RegressedRows:1, ImprovedFamilies:0, RegressedFamilies:0})
            throw new InvalidDataException("Incorrect paired outcome transitions.");
        try
        {
            PairSemantics("a","b","tiny",mixed,switched with {Items=switched.Items.Reverse().ToArray()},budget);
            throw new InvalidOperationException("Misordered comparison accepted.");
        }
        catch (InvalidDataException) { }
        try
        {
            PairSemantics("a","b","tiny",mixed,switched with
                {Overall=switched.Overall with {FamilyMacroAccuracy=.9}},budget);
            throw new InvalidOperationException("Altered family accuracy accepted.");
        }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS SNLI shuffled IDs, stable errors, ties, score margins, paired changes and family weights.");
    }
}
