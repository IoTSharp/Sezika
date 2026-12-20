using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record CacheEstimate(ulong BudgetBytes, int ShortRows, int MaximumRows,
    int ShortHits, int ReplayedLayers, long ReplayedTokenLayers, ulong PeakReservedBytes);

internal static partial class CorpusWorkflow
{
    // No GPU calls. Count replay work on the actual serial sequence, including
    // the order in which earlier examples raised the frame capacity.
    private static CacheEstimate[] EstimateCache(ModernBertConfig config, EncodedBatch[] batches,
        ulong localLimit, RunBudget budget)
    {
        long h = config.HiddenSize;
        // Embeddings, two outer norms, 3 head rows, and all encoder layers
        // except the identity first attention norm. Weight, gradient, m, v,
        // and the single checked-optimizer status word remain resident.
        long parameters = checked((config.VocabularySize + 4) * h +
            config.LayerCount * (4 * h * h + 3 * h * config.IntermediateSize + 2 * h));
        ulong resident = checked((ulong)parameters * 16 + 4);
        var results = new List<CacheEstimate>();
        foreach (ulong limit in new[] { localLimit, 14UL << 30 })
        foreach (int threshold in new[] { 0, 192, 224, 256, 320, 448 })
        {
            budget.Check();
            int capacity = 0, hits = 0, replays = 0;
            long replayTokens = 0;
            ulong peak = 0;
            ActivationLayout layout = default;
            foreach (var batch in batches)
            foreach (var example in batch.Examples)
            {
                budget.Check();
                int n = example.Ids.Length;
                int scores = checked(config.HeadCount * n * n);
                if (n > capacity)
                {
                    capacity = n;
                    ulong required = checked(resident + CudaFullEncoderTrainer.SerialFrameReservation(config, n));
                    if (required > limit) throw new InvalidDataException("Serial frame exceeds the modeled budget.");
                    layout = ActivationLayout.Create(config, n, scores, Math.Min(256UL << 20, limit - required), threshold);
                    peak = Math.Max(peak, required + layout.ExtraBytes);
                }
                int saved = layout.Available(n, scores);
                if (saved > layout.FullSlots) hits++;
                replays += config.LayerCount - saved;
                replayTokens += (long)n * (config.LayerCount - saved);
            }
            results.Add(new(limit, threshold, capacity, hits, replays, replayTokens, peak));
            Console.WriteLine($"plan_only budget={limit} short_rows={threshold} hits={hits} replays={replays} token_layers={replayTokens} reserved={peak}");
        }
        return results.ToArray();
    }
}
