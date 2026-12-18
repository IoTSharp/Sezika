using Sezika;

namespace Sezika.RepositoryTrainer;

internal static class CorpusBatch
{
    internal const int Size = 8;
    internal const string SnliSource = "stanfordnlp/snli";

    // Keep the accumulation order of the six-source experiment. The row's
    // candidates have already been permuted by semantic ID, seed and epoch.
    private static readonly int[][] Orders = [[0,1,2], [1,2,0], [2,0,1], [0,2,1], [1,0,2], [2,1,0]];

    internal static (TrainingRow Row, float Weight)[] Expand(
        (TrainingRow Row, float Weight)[] rows, RunBudget budget) => ExpandSpan(rows, budget);

    internal static (TrainingRow Row, float Weight)[] ExpandSpan(
        ReadOnlySpan<(TrainingRow Row, float Weight)> rows, RunBudget budget)
    {
        budget.Check();
        if (rows.Length is < 1 or > Size)
            throw new InvalidDataException("Expected one to eight original training rows.");
        int expanded = rows.Length;
        foreach (var (row, weight) in rows)
        {
            budget.Check();
            if (row is not { Split: "train", Source: { } source } || string.IsNullOrWhiteSpace(source.Dataset) ||
                !float.IsFinite(weight) || weight is <= 0 or > 1)
                throw new InvalidDataException("Expected a training row with a source and a positive bounded weight.");
            if (source.Dataset != SnliSource) continue;
            if (row.Type != MarkerQuestionType.Choice || row.Candidates.Length != 3 ||
                row.Target is not ([1f,0f,0f] or [0f,1f,0f] or [0f,0f,1f]) ||
                row.Candidates.Any(c => string.IsNullOrWhiteSpace(c.Id)) ||
                row.Candidates.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != 3)
                throw new InvalidDataException("Expected a three-way SNLI choice with distinct IDs and a hard label.");
            expanded += Orders.Length - 1;
        }

        // The GPU divides every gradient by the expanded count E. Multiplying
        // by E/B here gives each original row its weight/B across all variants.
        var result = new (TrainingRow Row, float Weight)[expanded];
        float scale = (float)expanded / rows.Length;
        int offset = 0;
        foreach (var (row, weight) in rows)
        {
            budget.Check();
            if (row.Source!.Dataset != SnliSource)
            {
                result[offset++] = (row, weight * scale);
                continue;
            }
            foreach (var order in Orders)
            {
                budget.Check();
                var variant = row with
                {
                    Candidates = [row.Candidates[order[0]], row.Candidates[order[1]], row.Candidates[order[2]]],
                    Target = [row.Target[order[0]], row.Target[order[1]], row.Target[order[2]]]
                };
                result[offset++] = (variant, weight * scale / Orders.Length);
            }
        }
        if (offset != expanded) throw new InvalidDataException("Wrong permutation denominator.");
        return result;
    }
}
