using System.Diagnostics;

namespace Sezika.Cuda.Diagnostics.Tests;

// Real, identity-checked mmBERT weights. Synthetic token IDs and nonzero
// diagnostic head only. One trainer at a time, no updates or checkpoint I/O.
internal static class EncoderPerformanceChecks
{
    private const ulong Limit = 5440UL * 1024 * 1024;
    private static readonly string[] Probes =
    [
        "head.linear.weight", "model.final_norm.weight", "model.layers.21.mlp.Wo.weight",
        "model.layers.10.attn.Wqkv.weight", "model.layers.0.attn.Wqkv.weight", "model.embeddings.norm.weight"
    ];

    internal static void Run(CudaDevice gpu, string path, Action<bool,string> check, CancellationToken token, bool tiny)
    {
        if (gpu.ProfilingEnabled || gpu.GetMemorySnapshot().FreeBytes < Limit + 512UL * 1024 * 1024)
            throw new InvalidOperationException("An idle GPU with at least 5952 MiB free and profiling disabled is required.");
        Console.WriteLine($"GPU={gpu.Info.Name} uuid={gpu.Info.Uuid} driver={gpu.Info.DriverVersion} limit={Limit}");
        using var package = IndependentModelLoader.Load(path, token);
        var config = package.Encoder.Config;
        Console.WriteLine($"Verified encoder={package.EncoderSha256} tokenizer={package.TokenizerSha256} layers={config.LayerCount}");
        Console.WriteLine($"baseline={CudaFullEncoderTrainer.BackwardManifestSha256} extension={GeneratedPerformance.ManifestSha256} combined={EncoderExperiment.Manifest}");
        int[] lengths = tiny ? [4, 3] : [161, 144, 168, 152, 176, 160, 148, 171];
        var examples = new FullEncoderExample[lengths.Length];
        float[] weights = [1f/6, 1.25f, 0.75f, 1, 1f/6, 1.5f, 0.5f, 1];
        weights = weights[..examples.Length];
        for (int b = 0; b < lengths.Length; b++)
        {
            token.ThrowIfCancellationRequested();
            int n = lengths[b];
            int[] ids = new int[n];
            for (int j = 0; j < n; j++) ids[j] = 1000 + (17 * j + 13 * b) % 997;
            examples[b] = (b % 3) switch
            {
                0 => new(ids, [n-1, 0, n/2], MarkerQuestionType.Choice, [0.1f, 0.7f, 0.2f]),
                1 => new(ids, [1, n-1], MarkerQuestionType.Boolean, [0.8f, 0.2f]),
                _ => new(ids, [0, n-2], MarkerQuestionType.Score, [0.25f, 0.75f])
            };
        }
        var head = new float[3 * config.HiddenSize];
        for (int i = 0; i < head.Length; i++) head[i] = ((i * 31 % 101) - 50) * 0.0002f;
        Console.WriteLine($"Synthetic lengths={string.Join(',', lengths)} tokens={lengths.Sum()} batch={lengths.Length}");
        var fp32 = new EncoderExperiment();
        var serial = new EncoderExperiment(GroupSize: 1, ExtraActivationBytes: 0);
        var mixed = fp32 with { HalfInputs = true };
        var lastOnly = fp32 with { ExtraActivationBytes = 0 };
        // Change one factor between adjacent controls. The baseline also has the
        // original kernels and marker readback, so its delta is a combined gain.
        (string Label, EncoderExperiment? Mode, int Interval)[] runs = tiny
            ? [("baseline", null, 1), ("packed", fp32, 4), ("half", mixed, 4)]
            : [("baseline", null, 1), ("packed", fp32, 4), ("serial-1", serial, 1), ("serial-4", serial, 4),
               ("group-last", lastOnly, 4), ("half", mixed, 4), ("packed", fp32, 4), ("baseline", null, 1)];
        var times = new Dictionary<string,List<double>>();
        double? referenceLoss = null;
        var referenceGradients = new Dictionary<string,float[]>();
        foreach (var (label, mode, interval) in runs)
        {
            token.ThrowIfCancellationRequested();
            if (!times.TryGetValue(label, out var samples)) times.Add(label, samples = []);
            RunArm(label, mode, interval, samples);
            var released = gpu.GetMemorySnapshot();
            check(released.OwnedBytes == 0 && released.LoadedModuleCount == 0 && released.ReleaseFailureCount == 0 &&
                released.PeakOwnedBytes <= Limit, $"arm={label} released peak_so_far={released.PeakOwnedBytes}");
        }
        if (tiny) return;
        foreach (var (label, samples) in times)
        {
            token.ThrowIfCancellationRequested();
            samples.Sort();
            double median = (samples[(samples.Count-1)/2] + samples[samples.Count/2]) / 2;
            Console.WriteLine($"MEDIAN arm={label} n={samples.Count} ms={median:F4} tokens_s={1000*lengths.Sum()/median:F2} min={samples[0]:F4} max={samples[^1]:F4}");
        }

        void RunArm(string label, EncoderExperiment? mode, int interval, List<double> samples)
        {
            using var trainer = new CudaFullEncoderTrainer(gpu, config, package.Encoder.Weights, head, Limit, token,
                optimized: true, synchronizationInterval: interval, experiment: mode);
            int rounds = tiny ? 1 : 3;
            for (int r = tiny ? 0 : -1; r < rounds; r++)
            {
                token.ThrowIfCancellationRequested();
                long fences = trainer.LayerSynchronizationCount, replay = trainer.ReplayedLayers, groups = trainer.PhysicalGroups;
                long start = Stopwatch.GetTimestamp();
                var result = trainer.BackwardWeightedBatch(examples, weights, 45, token);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (r >= 0) samples.Add(ms);
                long count = mode is null ? examples.Length : trainer.PhysicalGroups - groups;
                Console.WriteLine($"arm={label} round={r} ms={ms:F4} loss={result.Loss:R} groups={count} replays={trainer.ReplayedLayers-replay} layer_fences={trainer.LayerSynchronizationCount-fences} owned={gpu.GetMemorySnapshot().OwnedBytes}");
                if (result.TokenCount != lengths.Sum() || result.CompletedUpdates != 0 || !double.IsFinite(result.Loss))
                    throw new InvalidOperationException("Invalid diagnostic step.");
                if (r == rounds-1)
                {
                    bool half = mode?.HalfInputs == true;
                    referenceLoss ??= result.Loss;
                    double error = Math.Abs(referenceLoss.Value - result.Loss);
                    if (half) Console.WriteLine($"OBSERVE arm=half loss_abs={error:G6} fp32_loss_gate={error <= 2e-5}");
                    else check(error <= 2e-5, $"arm={label} loss_abs={error:G6}");
                    foreach (var name in Probes)
                    {
                        token.ThrowIfCancellationRequested();
                        var values = trainer.ReadParameter(name, gradient: true);
                        referenceGradients.TryAdd(name, values);
                        var reference = referenceGradients[name];
                        double norm = 0, difference = 0, maximum = 0;
                        for (int i = 0; i < values.Length; i++)
                        {
                            if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                            double delta = (double)values[i] - reference[i];
                            norm += (double)reference[i] * reference[i];
                            difference += delta * delta;
                            maximum = Math.Max(maximum, Math.Abs(delta));
                        }
                        double relative = Math.Sqrt(difference / norm);
                        if (norm <= 0 || !double.IsFinite(relative)) throw new ArithmeticException("Invalid gradient comparison.");
                        string summary = $"arm={label} tensor={name} max_abs={maximum:G6} relative_l2={relative:G6}";
                        if (half) Console.WriteLine($"OBSERVE {summary} fp32_gradient_gate={relative <= 1e-4}");
                        else check(relative <= 1e-4, summary);
                    }
                }
                trainer.DiscardBatchGradient();
            }
        }
    }
}
