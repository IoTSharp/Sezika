namespace Sezika.Cuda.Diagnostics.Tests;

internal static class FullEncoderOptimizationChecks
{
    internal static (ModernBertConfig Config, ModernBertWeights Weights, float[] Head) Fixture(CancellationToken token)
    {
        // Same nonzero two-layer fixture as FullTrainingChecks (global then local attention).
        var config = new ModernBertConfig
        {
            VocabularySize = 8, HiddenSize = 4, IntermediateSize = 6, LayerCount = 2,
            HeadCount = 2, MaxTokens = 4, GlobalAttentionEvery = 2, LocalAttention = 2
        };
        var seed = 17;
        float[] Values(int count, float scale = 0.12f) => Enumerable.Range(0, count).Select(_ =>
        {
            token.ThrowIfCancellationRequested();
            seed = unchecked(seed * 1664525 + 1013904223);
            return ((seed & 65535) / 65535f - 0.5f) * scale;
        }).ToArray();
        var weights = new ModernBertWeights
        {
            TokenEmbeddings = Values(32), EmbeddingNorm = [1, 0.9f, 1.1f, 0.95f], FinalNorm = [1, 1.1f, 0.9f, 1],
            Layers = Enumerable.Range(0, 2).Select(i => new ModernBertLayerWeights
            {
                AttentionNorm = i == 0 ? null : [0.9f, 1, 1.1f, 1], Qkv = Values(48), AttentionOutput = Values(16),
                MlpNorm = [1, 0.95f, 1.05f, 1], MlpUp = Values(48), MlpDown = Values(24)
            }).ToArray()
        };
        return (config, weights, Values(12, 0.8f));
    }

    internal static void Run(CudaDevice device, Action<bool, string> check, CancellationToken cancellation, bool tiny)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(100));
        var token = deadline.Token;
        var (config, weights, head) = Fixture(token);
        const ulong limit = 64UL * 1024 * 1024;
        using var reference = new CudaFullEncoderTrainer(device, config, weights, head, limit, token, optimized: false);
        using var candidate = new CudaFullEncoderTrainer(device, config, weights, head, limit, token);
        var parameters = reference.Parameters;
        var kinds = new[] { FullEncoderStateKind.Weight, FullEncoderStateKind.FirstMoment, FullEncoderStateKind.SecondMoment };
        var types = new[] { MarkerQuestionType.Choice, MarkerQuestionType.Boolean, MarkerQuestionType.Score };
        float[] target = [0.2f, 0.8f];
        var originalProfiling = device.ProfilingEnabled;
        try
        {
            for (var step = 0; step < (tiny ? 1 : types.Length); step++)
            {
                token.ThrowIfCancellationRequested();
                int[] ids = step == 1 ? [3, 2, 1] : [1, 2, 1, 3];
                int[] markers = [1, ids.Length - 1];
                var type = types[step];
                // Count launches on the first pair only. Other steps exercise the normal asynchronous path.
                device.ProfilingEnabled = step == 0;
                var start = device.GetTelemetry().KernelLaunchCount;
                var expected = reference.Backward(ids, markers, type, target, 30, token);
                var middle = device.GetTelemetry().KernelLaunchCount;
                var observed = candidate.Backward(ids, markers, type, target, 30, token);
                var end = device.GetTelemetry().KernelLaunchCount;
                device.ProfilingEnabled = false;
                if (step == 0)
                    check(middle - start - (end - middle) == 3L * config.LayerCount,
                        $"backward replay skips one projection, copy and add per layer ({middle - start} vs {end - middle})");
                check(Math.Abs(expected.Loss - observed.Loss) <= 2e-6, $"{type} loss matches scalar GPU reference");
                foreach (var parameter in parameters)
                {
                    token.ThrowIfCancellationRequested();
                    var name = parameter.Name;
                    var gradient = candidate.ReadParameter(name, gradient: true);
                    Compare(reference.ReadParameter(name, gradient: true), gradient, name + " gradient", token);
                    if (name.EndsWith(".mlp.Wo.weight", StringComparison.Ordinal))
                        check(gradient.Any(g => g != 0), $"{type} nonzero down-projection gradient for {name}");
                }
                reference.ApplyAdamW(1e-5f, 1e-3f, cancellationToken: token);
                candidate.ApplyAdamW(1e-5f, 1e-3f, cancellationToken: token);
                foreach (var parameter in parameters)
                foreach (var kind in kinds)
                {
                    token.ThrowIfCancellationRequested();
                    var name = parameter.Name;
                    Compare(reference.ReadState(name, kind), candidate.ReadState(name, kind), name + " " + kind, token);
                }
                check(reference.CompletedUpdates == step + 1 && candidate.CompletedUpdates == step + 1,
                    $"{type} all gradients, weights, AdamW moments and update count match");
            }
        }
        finally { device.ProfilingEnabled = originalProfiling; }
        CheckBatch(device, config, weights, head, limit, check, token, tiny);
    }

    private static void CheckBatch(CudaDevice device, ModernBertConfig config, ModernBertWeights weights,
        float[] head, ulong limit, Action<bool, string> check, CancellationToken token, bool tiny)
    {
        FullEncoderExample[] examples =
        [
            new([3, 2, 1], [1, 2], MarkerQuestionType.Boolean, [0.3f, 0.7f]),
            new([1, 2, 1, 3], [0, 1, 3], MarkerQuestionType.Choice, [0.1f, 0.7f, 0.2f]),
            new([2, 1, 4], [0, 2], MarkerQuestionType.Score, [0.8f, 0.2f])
        ];
        if (tiny) examples = examples[..2];
        using var single = new CudaFullEncoderTrainer(device, config, weights, head, limit, token);
        using var batch = new CudaFullEncoderTrainer(device, config, weights, head, limit, token);
        var parameters = single.Parameters;
        var sums = parameters.ToDictionary(p => p.Name, p => new double[p.Elements]);
        var original = parameters.ToDictionary(p => p.Name, p => single.ReadParameter(p.Name));
        double totalLoss = 0;
        foreach (var row in examples)
        {
            token.ThrowIfCancellationRequested();
            totalLoss += single.Backward(row.Ids, row.Markers, row.Type, row.Target, 30, token).Loss;
            foreach (var p in parameters)
            {
                token.ThrowIfCancellationRequested();
                var gradient = single.ReadParameter(p.Name, gradient: true);
                var sum = sums[p.Name];
                for (var i = 0; i < sum.Length; i++) sum[i] += gradient[i];
            }
        }
        var reported = 0;
        var result = batch.BackwardBatch(examples, 30, token, (done, total) =>
        {
            check(done == ++reported && total == examples.Length, $"batch progress {done}/{total}");
            Reject(() => batch.ReadState(parameters[0].Name, FullEncoderStateKind.Weight));
            Reject(() => batch.ApplyAdamW(1e-5f, 1e-3f, cancellationToken: token));
        });
        check(reported == examples.Length && result.CompletedUpdates == 0 && batch.CompletedUpdates == 0 &&
            result.TokenCount == examples.Sum(r => r.Ids.Length) && result.CandidateCount == examples.Sum(r => r.Markers.Length) &&
            Math.Abs(totalLoss / examples.Length - result.Loss) < 1e-7, "batch mean loss, record progress and total counts");
        Reject(() => batch.ReadState(parameters[0].Name, FullEncoderStateKind.FirstMoment));
        Reject(() => batch.BackwardBatch(examples, 30, token));
        var first = examples[0];
        Reject(() => batch.Backward(first.Ids, first.Markers, first.Type, first.Target, 30, token));
        foreach (var p in parameters)
        {
            token.ThrowIfCancellationRequested();
            var mean = sums[p.Name].Select(s => (float)(s / examples.Length)).ToArray();
            Compare(mean, batch.ReadParameter(p.Name, gradient: true), p.Name + " mean gradient", token);
        }
        batch.ApplyAdamW(1e-5f, 1e-3f, cancellationToken: token);
        Reject(() => batch.ApplyAdamW(1e-5f, 1e-3f, cancellationToken: token));
        foreach (var p in parameters)
        {
            token.ThrowIfCancellationRequested();
            var rate = p.IsHead ? 1e-3 : 1e-5;
            var decay = p.WeightDecay ? 0.01 : 0;
            var mean = sums[p.Name].Select(s => s / examples.Length).ToArray();
            var expected = mean.Select((g, i) => (float)(original[p.Name][i] * (1 - rate * decay) -
                rate * g / (Math.Abs(g) + 1e-8))).ToArray();
            Compare(expected, batch.ReadState(p.Name, FullEncoderStateKind.Weight), p.Name + " batch AdamW", token);
            Compare(mean.Select(g => (float)(0.1 * g)).ToArray(), batch.ReadState(p.Name, FullEncoderStateKind.FirstMoment),
                p.Name + " batch first moment", token);
            Compare(mean.Select(g => (float)(0.001 * g * g)).ToArray(), batch.ReadState(p.Name, FullEncoderStateKind.SecondMoment),
                p.Name + " batch second moment", token);
        }
        check(batch.CompletedUpdates == 1, "one AdamW update on mean gradient, all tensors and both moments");
        if (tiny) return;
        using var restored = new CudaFullEncoderTrainer(device, config, weights, head, limit, token);
        restored.RestoreState(1, (p, kind) => batch.ReadState(p.Name, kind), token);
        batch.Backward(first.Ids, first.Markers, first.Type, first.Target, 30, token);
        restored.BackwardBatch([first], 30, token);
        batch.ApplyAdamW(1e-5f, 1e-3f, cancellationToken: token);
        restored.ApplyAdamW(1e-5f, 1e-3f, cancellationToken: token);
        foreach (var p in parameters)
        foreach (var kind in new[] { FullEncoderStateKind.Weight, FullEncoderStateKind.FirstMoment, FullEncoderStateKind.SecondMoment })
        {
            token.ThrowIfCancellationRequested();
            if (!batch.ReadState(p.Name, kind).AsSpan().SequenceEqual(restored.ReadState(p.Name, kind)))
                throw new ArithmeticException($"Restored batch-of-one continuation differs for {p.Name}/{kind}.");
        }
        check(restored.CompletedUpdates == 2, "restored batch of one agrees with legacy single-record continuation");
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var interrupted = false;
        try { batch.BackwardBatch(examples, 30, cancelled.Token, (_, _) => cancelled.Cancel()); }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { interrupted = true; }
        Reject(() => batch.ReadState(parameters[0].Name, FullEncoderStateKind.Weight));
        Reject(() => batch.ApplyAdamW(1e-5f, 1e-3f, cancellationToken: token));
        check(interrupted && batch.CompletedUpdates == 2, "cancelled partial batch cannot update or checkpoint");
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Batch boundary violation was accepted.");
    }

    internal static void Compare(float[] expected, float[] actual, string name, CancellationToken token)
    {
        if (expected.Length != actual.Length || expected.Length is < 1 or > 48)
            throw new InvalidOperationException($"Unexpected tiny tensor size for {name}.");
        for (var i = 0; i < expected.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!float.IsFinite(expected[i]) || !float.IsFinite(actual[i]) ||
                Math.Abs(expected[i] - actual[i]) > 2e-6f + 2e-5f * Math.Abs(expected[i]))
                throw new ArithmeticException($"{name}[{i}] scalar={expected[i]:R}, optimized={actual[i]:R}.");
        }
    }
}
