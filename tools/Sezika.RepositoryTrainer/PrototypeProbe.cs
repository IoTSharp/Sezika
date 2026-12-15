using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal static class PrototypeProbe
{
    internal static int Matches(CudaDevice device, ModernBertConfig config, ModernBertWeights weights,
        TokenizerJson tokenizer, TrainingRow[] train, TrainingRow[] dev, RunBudget budget)
    {
        budget.Check();
        if (train.Length != 96 || dev.Length != 96 || config.HiddenSize is < 1 or > 4096)
            throw new InvalidDataException("Expected 96 support and 96 query records.");
        var families = new HashSet<string>(StringComparer.Ordinal);
        string Label(TrainingRow row, string split)
        {
            budget.Check();
            Corpus.Validate(row);
            if (row.Split != split || row.Type != MarkerQuestionType.Choice || row.Candidates.Length != 12 ||
                row.Target.Count(x => x == 1) != 1 || row.Target.Any(x => x is not (0 or 1)) || !families.Add(row.Family))
                throw new InvalidDataException("Prototype probe requires disjoint one-hot 12-way records.");
            return row.Candidates[Array.IndexOf(row.Target, 1f)].Id;
        }
        var support = train.Select(row => Label(row, "train")).ToArray();
        var expected = dev.Select(row => Label(row, "development")).ToArray();
        var classes = support.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (classes.Length != 12 || classes.Any(id => support.Count(x => x == id) != 8 || expected.Count(x => x == id) != 8))
            throw new InvalidDataException("Prototype class counts differ.");

        int width = config.HiddenSize;
        using var encoder = new CudaModernBertEncoder(device, config, weights, budget.Token);
        var processed = 0;
        double[] Feature(string state)
        {
            budget.Check();
            var ids = tokenizer.Encode(state, Math.Min(config.MaxTokens, 512), true, budget.Token);
            if (ids.Length < 3 || ids[0] != tokenizer.BosId || ids[^1] != tokenizer.EosId)
                throw new InvalidDataException("Missing state tokens or special-token boundary.");
            var hidden = encoder.Encode(ids, budget.Token);
            if (hidden.Length != ids.Length * width) throw new InvalidDataException("Unexpected hidden shape.");
            var vector = new double[width];
            for (var token = 1; token < ids.Length - 1; token++)
            {
                budget.Check();
                for (var d = 0; d < width; d++) vector[d] += hidden[token * width + d];
            }
            for (var d = 0; d < width; d++) vector[d] /= ids.Length - 2;
            if (++processed == 1 || processed % 32 == 0) Console.WriteLine($"prototype state features={processed}/192");
            return vector;
        }

        // Only support inputs determine the center and prototypes. Query features
        // depend solely on the message and the frozen encoder, never on options.
        var vectors = train.Select(row => Feature(row.State)).ToArray();
        var center = new double[width];
        foreach (var vector in vectors)
        {
            budget.Check();
            for (var d = 0; d < width; d++) center[d] += vector[d] / vectors.Length;
        }
        void Normalize(double[] vector, bool centerSample)
        {
            budget.Check();
            double squared = 0;
            for (var d = 0; d < width; d++)
            {
                if (centerSample) vector[d] -= center[d];
                squared += vector[d] * vector[d];
            }
            if (!double.IsFinite(squared) || squared <= 0) throw new ArithmeticException("Degenerate prototype feature.");
            var norm = Math.Sqrt(squared);
            for (var d = 0; d < width; d++) vector[d] /= norm;
        }
        var prototypes = classes.ToDictionary(id => id, _ => new double[width], StringComparer.Ordinal);
        for (var i = 0; i < vectors.Length; i++)
        {
            Normalize(vectors[i], true);
            var prototype = prototypes[support[i]];
            for (var d = 0; d < width; d++) prototype[d] += vectors[i][d] / 8;
        }
        foreach (var prototype in prototypes.Values) Normalize(prototype, false);
        int matches = 0, ties = 0;
        for (var i = 0; i < dev.Length; i++)
        {
            var query = Feature(dev[i].State);
            Normalize(query, true);
            var best = double.NegativeInfinity;
            string? winner = null;
            foreach (var (id, prototype) in prototypes)
            {
                budget.Check();
                double score = 0;
                for (var d = 0; d < width; d++) score += prototype[d] * query[d];
                if (score > best) { best = score; winner = id; }
                else if (score == best) winner = null;
            }
            if (winner == null) ties++;
            else if (winner == expected[i]) matches++;
        }
        Console.WriteLine($"prototype matches={matches}/96,ties={ties},updates=0");
        return matches;
    }
}
