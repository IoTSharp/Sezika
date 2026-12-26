using System.Diagnostics;

namespace Sezika.Cuda.Diagnostics.Tests;

// Measures activation-cache candidates on the same GPU and model identity.
// This is a synthetic shape probe. It does not update weights or admit a
// production training plan.
internal static class ActivationCachePerformanceChecks
{
    private const ulong Limit = 6000UL * 1024 * 1024;
    private static readonly string[] Probes =
    [
        "head.linear.weight", "model.final_norm.weight", "model.layers.21.mlp.Wo.weight",
        "model.layers.10.attn.Wqkv.weight", "model.layers.0.attn.Wqkv.weight"
    ];

    internal static void Run(CudaDevice gpu, string path, Action<bool, string> check,
        CancellationToken token, bool tiny, bool compareAdaptive = false)
    {
        if (gpu.ProfilingEnabled || gpu.GetMemorySnapshot().FreeBytes < Limit + 512UL * 1024 * 1024)
            throw new InvalidOperationException("An idle GPU with at least 6512 MiB free and profiling disabled is required.");

        using var package = IndependentModelLoader.Load(path, token);
        var config = package.Encoder.Config;
        int[] lengths = compareAdaptive
            ? tiny ? [256, 128, 32, 32] : [1073, 618, 427, 160, 107, 106, 88, 63]
            : tiny ? [256, 64, 64, 64] : [1024, 128, 128, 128, 128, 128, 128, 128];
        (int ExtraMiB, int ShortRows)[] candidates = tiny
            ? [(64, 0), (64, 64), (64, 128)]
            : [(256, 0), (256, 192), (256, 256), (256, 320), (512, 192), (512, 256), (768, 256)];
        var examples = new FullEncoderExample[lengths.Length];
        var weights = Enumerable.Repeat(1f, lengths.Length).ToArray();
        for (int b = 0; b < lengths.Length; b++)
        {
            token.ThrowIfCancellationRequested();
            int n = lengths[b];
            int[] ids = new int[n];
            for (int j = 0; j < n; j++) ids[j] = 1000 + (17 * j + 13 * b) % 997;
            examples[b] = (b & 1) == 0
                ? new(ids, [n - 1, 0], MarkerQuestionType.Boolean, [0.8f, 0.2f])
                : new(ids, [0, n - 1], MarkerQuestionType.Choice, [0.25f, 0.75f]);
        }

        var head = new float[3 * config.HiddenSize];
        for (int i = 0; i < head.Length; i++) head[i] = ((i * 31 % 101) - 50) * 0.0002f;
        Console.WriteLine($"GPU={gpu.Info.Name} uuid={gpu.Info.Uuid} driver={gpu.Info.DriverVersion} limit={Limit}");
        Console.WriteLine($"Verified encoder={package.EncoderSha256} tokenizer={package.TokenizerSha256} layers={config.LayerCount}");
        Console.WriteLine($"Synthetic lengths={string.Join(',', lengths)} tokens={lengths.Sum()} batch={lengths.Length}");

        double? referenceLoss = null;
        var referenceGradients = new Dictionary<string, float[]>(StringComparer.Ordinal);
        var medians = new Dictionary<(int MiB, int Rows, string Label), List<double>>();
        int rounds = tiny ? 1 : 3;

        var runs = candidates.Select(x => (x.ExtraMiB, x.ShortRows, Adaptive: false)).ToArray();
        if (compareAdaptive)
        {
            int mib = tiny ? 64 : 768, rows = tiny ? 64 : 256;
            runs = tiny ? [(mib, rows, false), (mib, rows, true)] :
                [(mib, rows, false), (mib, rows, true), (mib, rows, true), (mib, rows, false)];
        }
        foreach (var (extraMiB, shortRows, adaptive) in runs)
        {
            token.ThrowIfCancellationRequested();
            gpu.ResetTelemetry();
            string label = $"cache-{extraMiB}-{shortRows}" + (adaptive ? "-adaptive" : "");
            var key = (extraMiB, shortRows, label);
            if (!medians.TryGetValue(key, out var samples)) medians[key] = samples = [];
            var mode = new EncoderExperiment(GroupSize: compareAdaptive ? 8 : 1, ExtraActivationBytes: (ulong)extraMiB << 20,
                ShortCacheRows: shortRows, OrderedGroups: true, AdaptiveActivations: adaptive);
            using (var trainer = new CudaFullEncoderTrainer(gpu, config, package.Encoder.Weights, head, Limit,
                token, optimized: true, synchronizationInterval: 4, experiment: mode))
            {
                for (int r = -1; r < rounds; r++)
                {
                    token.ThrowIfCancellationRequested();
                    long groups = trainer.PhysicalGroups;
                    long replays = trainer.ReplayedLayers;
                    long readbacks = trainer.PackedLossReadbacks;
                    long started = Stopwatch.GetTimestamp();
                    var result = trainer.BackwardWeightedBatch(examples, weights, 120, token);
                    double milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (r >= 0) samples.Add(milliseconds);
                    Console.WriteLine($"arm={label} round={r} ms={milliseconds:F4} loss={result.Loss:R} frames={trainer.WorkspaceGeneration} " +
                        $"groups={trainer.PhysicalGroups - groups} replays={trainer.ReplayedLayers - replays} " +
                        $"layer_fences={trainer.LayerSynchronizationCount} loss_readbacks={trainer.PackedLossReadbacks - readbacks} " +
                        $"owned={gpu.GetMemorySnapshot().OwnedBytes}");

                    if (result.TokenCount != lengths.Sum() || result.CompletedUpdates != 0 || !double.IsFinite(result.Loss))
                        throw new InvalidOperationException("Invalid activation-cache diagnostic step.");
                    referenceLoss ??= result.Loss;
                    if (compareAdaptive && (BitConverter.DoubleToInt64Bits(referenceLoss.Value) != BitConverter.DoubleToInt64Bits(result.Loss) ||
                        trainer.WorkspaceGeneration != 1 || trainer.PackedLossReadbacks - readbacks != 1 ||
                        trainer.PhysicalGroups - groups != (tiny ? 3 : 6) ||
                        !tiny && trainer.ReplayedLayers - replays != (adaptive ? 14 : 66)))
                        throw new InvalidDataException($"Adaptive cache loss, shape or replay mismatch for {label}.");
                    check(Math.Abs(referenceLoss.Value - result.Loss) <= 2e-5,
                        $"{label} loss_abs={Math.Abs(referenceLoss.Value - result.Loss):G6}");
                    foreach (string name in Probes)
                    {
                        token.ThrowIfCancellationRequested();
                        var values = trainer.ReadParameter(name, gradient: true);
                        if (referenceGradients.TryGetValue(name, out var reference))
                        {
                            if (compareAdaptive && !System.Runtime.InteropServices.MemoryMarshal.AsBytes(reference.AsSpan())
                                .SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan())))
                                throw new InvalidDataException($"Gradient bits differ for {label} {name}.");
                            Compare(reference, values, $"{label} tensor={name}", check, token);
                        }
                        else if (r >= 0)
                            referenceGradients[name] = values;
                    }
                    trainer.DiscardBatchGradient();
                }
            }
            var released = gpu.GetMemorySnapshot();
            check(released.OwnedBytes == 0 && released.OwnedAllocationCount == 0 && released.LoadedModuleCount == 0 &&
                released.ReleaseFailureCount == 0 && released.PeakOwnedBytes <= Limit, $"{label} released peak={released.PeakOwnedBytes}");
            samples.Sort();
            double median = (samples[(samples.Count - 1) / 2] + samples[samples.Count / 2]) / 2;
            Console.WriteLine($"MEDIAN arm={label} n={samples.Count} ms={median:F4} " +
                $"tokens_s={1000 * lengths.Sum() / median:F2} min={samples[0]:F4} max={samples[^1]:F4}");
        }

        foreach (var ((extraMiB, shortRows, label), samples) in medians)
        {
            samples.Sort();
            double median = (samples[(samples.Count - 1) / 2] + samples[samples.Count / 2]) / 2;
            Console.WriteLine(compareAdaptive ? $"SUMMARY arm={label} n={samples.Count} median_ms={median:F4}" :
                $"SUMMARY extra_mib={extraMiB} short_rows={shortRows} median_ms={median:F4}");
        }
    }

    private static void Compare(float[] reference, float[] current, string name,
        Action<bool, string> check, CancellationToken token)
    {
        if (reference.Length != current.Length) throw new InvalidDataException($"Length differs for {name}.");
        double norm = 0, difference = 0, maximum = 0;
        for (int i = 0; i < reference.Length; i++)
        {
            if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
            double delta = (double)current[i] - reference[i];
            norm += (double)reference[i] * reference[i];
            difference += delta * delta;
            maximum = Math.Max(maximum, Math.Abs(delta));
        }
        double relative = Math.Sqrt(difference / Math.Max(norm, double.Epsilon));
        check(maximum <= 2e-5 && relative <= 1e-4,
            $"{name} max_abs={maximum:G6} relative_l2={relative:G6}");
    }
}
