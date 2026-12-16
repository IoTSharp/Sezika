namespace Sezika.Cuda.Diagnostics.Tests;

internal static class ActiveHeadChecks
{
    private const float HeadRate = 0.003f;
    private const float BooleanRate = HeadRate / 10;
    private const float Decay = 0.02f;
    private const string Head = "head.linear.weight";
    private static readonly FullEncoderStateKind[] Kinds =
        [FullEncoderStateKind.Weight, FullEncoderStateKind.FirstMoment, FullEncoderStateKind.SecondMoment];

    internal static void ValidateClocks(Action<bool, string> check)
    {
        var first = default(HeadUpdateCounts).Advance(1 << (int)MarkerQuestionType.Boolean);
        check(first == new HeadUpdateCounts(0, 1, 0), "Boolean clock maps to physical row 2");
        var second = first.Advance((1 << (int)MarkerQuestionType.Score) | (1 << (int)MarkerQuestionType.Choice));
        second.Validate(2);
        check(second == new HeadUpdateCounts(1, 1, 1), "multiple clocks advance in a mixed batch");
        Reject<InvalidDataException>(() => new HeadUpdateCounts(2, 1, 0).Validate(1));
        Reject<InvalidDataException>(() => new HeadUpdateCounts(0, 1, 0).Validate(2));
        Reject<InvalidDataException>(() => new HeadUpdateCounts(-1, 1, 1).Validate(1));
        Reject<InvalidOperationException>(() => first.Advance(0));
        Reject<InvalidOperationException>(() => first.Advance(8));
        check(second.For(MarkerQuestionType.Score) == 1, "invalid clocks and masks rejected");
    }

    internal static void Run(CudaDevice device, Action<bool, string> check, CancellationToken token, bool tiny)
    {
        CheckLayerSynchronization(device, check, token, tiny);
        var (config, weights, head) = FullEncoderOptimizationChecks.Fixture(token);
        const ulong limit = 64UL * 1024 * 1024;
        using var model = new CudaFullEncoderTrainer(device, config, weights, head, limit, token);
        FullEncoderExample boolean = new([3, 2, 1], [1, 2], MarkerQuestionType.Boolean, [0.3f, 0.7f]);
        FullEncoderExample choice = new([1, 2, 1, 3], [0, 1, 3], MarkerQuestionType.Choice, [0.1f, 0.7f, 0.2f]);
        FullEncoderExample score = new([2, 1, 4], [0, 2], MarkerQuestionType.Score, [0.8f, 0.2f]);
        FullEncoderExample[] first = tiny ? [boolean] : [boolean, choice, boolean];
        float[] factors = tiny ? [0.25f] : [0.25f, 1.5f, 1f / 24f];
        Reject<ArgumentException>(() => model.BackwardWeightedBatch(first, [], 30, token));
        Reject<ArgumentOutOfRangeException>(() => model.BackwardWeightedBatch([boolean], [float.NaN], 30, token));
        Reject<ArgumentOutOfRangeException>(() => model.BackwardWeightedBatch([boolean], [0], 30, token));
        Reject<ArgumentOutOfRangeException>(() => model.BackwardWeightedBatch([boolean], [65], 30, token));
        check(model.CompletedUpdates == 0, "weight bounds and cardinality checked before accumulation");

        // Independently combine unweighted scalar GPU gradients in double precision.
        using var reference = new CudaFullEncoderTrainer(device, config, weights, head, limit, token, optimized: false);
        var parameters = model.Parameters;
        var means = parameters.ToDictionary(p => p.Name, p => new double[p.Elements]);
        double expectedLoss = 0;
        for (var i = 0; i < first.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = first[i];
            var ratio = (double)factors[i] / first.Length;
            expectedLoss += ratio * reference.Backward(row.Ids, row.Markers, row.Type, row.Target, 30, token).Loss;
            foreach (var p in parameters)
            {
                token.ThrowIfCancellationRequested();
                var gradient = reference.ReadParameter(p.Name, gradient: true);
                var mean = means[p.Name];
                if (mean.Length > 48) throw new InvalidOperationException("Unexpected tiny tensor size.");
                for (var j = 0; j < mean.Length; j++) mean[j] += gradient[j] * ratio;
            }
            check(true, $"scalar gradient {i + 1}/{first.Length}");
        }
        var before = HeadState(model);
        var result = model.BackwardWeightedBatch(first, factors, 30, token);
        check(Math.Abs(result.Loss - expectedLoss) < 2e-6 && result.TokenCount == first.Sum(r => r.Ids.Length),
            "weighted loss divided by record count and unpadded token count");
        foreach (var p in parameters)
        {
            token.ThrowIfCancellationRequested();
            FullEncoderOptimizationChecks.Compare(means[p.Name].Select(g => (float)g).ToArray(),
                model.ReadParameter(p.Name, gradient: true), p.Name + " weighted gradient", token);
        }
        check(means["model.embeddings.tok_embeddings.weight"].Any(x => x != 0),
            "weighted scalar reference agrees for all encoder and head gradients");
        var clocks = new HeadUpdateCounts(tiny ? 0 : 1, 1, 0);
        void RejectRate(float rate) => Reject<ArgumentOutOfRangeException>(
            () => model.ApplyActiveAdamW(1e-5f, HeadRate, rate, Decay, token));
        RejectRate(float.NaN);
        RejectRate(float.PositiveInfinity);
        RejectRate(0);
        RejectRate(-0.001f);
        RejectRate(0.101f);
        check(model.CompletedUpdates == 0 && model.CompletedHeadUpdates == default,
            "invalid Boolean rates rejected before consuming the pending gradient");
        ApplyAndCompare(model, before, clocks, 1, check, token, BooleanRate);
        if (tiny) return;

        before = HeadState(model);
        model.BackwardWeightedBatch([score], [0.75f], 30, token);
        Reject<InvalidOperationException>(() => model.ApplyAdamW(1e-5f, HeadRate, Decay, token));
        ApplyAndCompare(model, before, new(1, 1, 1), 2, check, token);

        using var resumed = new CudaFullEncoderTrainer(device, config, weights, head, limit, token);
        Reject<InvalidDataException>(() => resumed.RestoreActiveState(2, default, (_, _) => throw new Exception("Invalid clocks accepted"), token));
        resumed.RestoreActiveState(2, model.CompletedHeadUpdates, (p, k) => model.ReadState(p.Name, k), token);
        before = HeadState(model);
        model.BackwardWeightedBatch([boolean, score], [1, 0.25f], 30, token);
        resumed.BackwardWeightedBatch([boolean, score], [1, 0.25f], 30, token);
        ApplyAndCompare(model, before, new(1, 2, 2), 3, check, token, BooleanRate);
        resumed.ApplyActiveAdamW(1e-5f, HeadRate, BooleanRate, Decay, token);
        foreach (var p in parameters)
        foreach (var kind in Kinds)
        {
            token.ThrowIfCancellationRequested();
            if (!EqualBits(model.ReadState(p.Name, kind), resumed.ReadState(p.Name, kind)))
                throw new ArithmeticException($"Restored {p.Name}/{kind} differs.");
        }
        check(model.CompletedHeadUpdates == resumed.CompletedHeadUpdates && resumed.CompletedUpdates == 3,
            "bit-identical replay after restoring all moments, weights and head clocks");

        // Branch from identical restored state, changing only the Boolean learning rate.
        before = HeadState(model);
        model.BackwardWeightedBatch([choice, boolean, score], [1, 1, 1], 30, token);
        resumed.BackwardWeightedBatch([choice, boolean, score], [1, 1, 1], 30, token);
        ApplyAndCompare(model, before, new(2, 3, 3), 4, check, token, BooleanRate);
        resumed.ApplyActiveAdamW(1e-5f, HeadRate, Decay, token);
        foreach (var p in parameters)
        foreach (var kind in Kinds)
        {
            token.ThrowIfCancellationRequested();
            var slow = model.ReadState(p.Name, kind);
            var standard = resumed.ReadState(p.Name, kind);
            if (p.Name == Head && kind == FullEncoderStateKind.Weight)
            {
                int width = config.HiddenSize, start = (int)MarkerQuestionType.Boolean * width;
                check(!EqualBits(slow.AsSpan(start, width), standard.AsSpan(start, width)),
                    "Boolean learning rate changes its active row");
                standard.AsSpan(start, width).CopyTo(slow.AsSpan(start, width));
            }
            if (!EqualBits(slow, standard))
                throw new ArithmeticException($"Unexpected learning-rate effect on {p.Name}/{kind}.");
        }
        check(model.CompletedHeadUpdates == resumed.CompletedHeadUpdates && resumed.CompletedUpdates == 4,
            "Boolean learning rate leaves encoder, other head weights, all moments and clocks identical for this update");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        Reject<OperationCanceledException>(() => resumed.BackwardWeightedBatch(first, factors, 30, cancel.Token, (_, _) => cancel.Cancel()));
        Reject<InvalidOperationException>(() => resumed.ApplyActiveAdamW(1e-5f, HeadRate, Decay, token));
        Reject<InvalidOperationException>(() => resumed.ReadState(Head, FullEncoderStateKind.Weight));
        check(model.CompletedHeadUpdates == resumed.CompletedHeadUpdates && resumed.CompletedUpdates == 4,
            "partial batch cannot publish an update or checkpoint");
    }

    private static float[][] HeadState(CudaFullEncoderTrainer model) =>
        Kinds.Select(kind => model.ReadState(Head, kind)).ToArray();

    private static void CheckLayerSynchronization(CudaDevice device, Action<bool, string> check,
        CancellationToken cancellation, bool tiny)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        const ulong limit = 64UL * 1024 * 1024;
        var (baseConfig, source, head) = FullEncoderOptimizationChecks.Fixture(token);
        var config = baseConfig with { LayerCount = tiny ? 1 : 5 };
        var first = source.Layers[0];
        var next = source.Layers[1];
        // Each layer is uploaded independently. Five layers exercise both a full
        // group and the trailing partial group, in both traversal directions.
        var weights = new ModernBertWeights
        {
            TokenEmbeddings = source.TokenEmbeddings, EmbeddingNorm = source.EmbeddingNorm,
            FinalNorm = source.FinalNorm, Layers = tiny ? [first] : [first, next, next, next, next]
        };
        void RejectInterval(int interval) => Reject<ArgumentOutOfRangeException>(() =>
        {
            using var invalid = new CudaFullEncoderTrainer(device, config, weights, interval, head, limit, token);
        });
        RejectInterval(0);
        RejectInterval(2);
        RejectInterval(5);
        using var baseline = new CudaFullEncoderTrainer(device, config, weights, head, limit, token);
        using var grouped = new CudaFullEncoderTrainer(device, config, weights, 4, head, limit, token);
        FullEncoderExample row = new([3, 2, 1], [1, 2], MarkerQuestionType.Boolean, [0.3f, 0.7f]);
        FullEncoderExample longer = new([1, 2, 1, 3], [0, 1, 3], MarkerQuestionType.Choice, [0.1f, 0.7f, 0.2f]);
        FullEncoderExample[] batch = tiny ? [row] : [longer, row];
        float[] factors = tiny ? [0.25f] : [1.5f, 0.25f];
        int groups = tiny ? 1 : 2;
        static bool SameLoss(double x, double y) => BitConverter.DoubleToInt64Bits(x) == BitConverter.DoubleToInt64Bits(y);
        FullEncoderPrediction Predict(CudaFullEncoderTrainer trainer) =>
            trainer.Evaluate(row.Ids, row.Markers, row.Type, row.Target, token);
        var a = Predict(baseline);
        var b = Predict(grouped);
        check(SameLoss(a.Loss, b.Loss) && EqualBits(a.Probabilities, b.Probabilities) &&
            baseline.LayerSynchronizationCount == config.LayerCount && grouped.LayerSynchronizationCount == groups,
            $"evaluation agrees bitwise with {groups} waits for {config.LayerCount} layers");
        var x = baseline.BackwardWeightedBatch(batch, factors, 30, token);
        var y = grouped.BackwardWeightedBatch(batch, factors, 30, token);
        int directions = 1 + 2 * batch.Length;
        check(SameLoss(x.Loss, y.Loss) && x == y &&
            baseline.LayerSynchronizationCount == config.LayerCount * directions &&
            grouped.LayerSynchronizationCount == groups * directions,
            "batch loss and synchronization counts agree across forward and reverse traversal");
        var parameters = baseline.Parameters;
        if (parameters.Count != 3 + 6 * config.LayerCount)
            throw new InvalidOperationException("Unexpected synchronization fixture parameter count.");
        foreach (var p in parameters)
        {
            token.ThrowIfCancellationRequested();
            if (!EqualBits(baseline.ReadParameter(p.Name, true), grouped.ReadParameter(p.Name, true)))
                throw new ArithmeticException($"Grouped gradient differs for {p.Name}.");
        }
        check(true, "grouped encoder and head gradients agree bitwise");
        baseline.ApplyActiveAdamW(1e-5f, HeadRate, BooleanRate, Decay, token);
        grouped.ApplyActiveAdamW(1e-5f, HeadRate, BooleanRate, Decay, token);
        foreach (var p in parameters)
        foreach (var kind in Kinds)
        {
            token.ThrowIfCancellationRequested();
            if (!EqualBits(baseline.ReadState(p.Name, kind), grouped.ReadState(p.Name, kind)))
                throw new ArithmeticException($"Grouped AdamW differs for {p.Name}/{kind}.");
        }
        check(baseline.CompletedUpdates == 1 && grouped.CompletedUpdates == 1 &&
            baseline.CompletedHeadUpdates == grouped.CompletedHeadUpdates,
            "grouped AdamW weights, both moments and clocks agree bitwise");
    }

    private static void ApplyAndCompare(CudaFullEncoderTrainer model, float[][] before, HeadUpdateCounts next,
        int step, Action<bool, string> check, CancellationToken token, float? booleanRate = null)
    {
        var old = model.CompletedHeadUpdates;
        var gradient = model.ReadParameter(Head, gradient: true);
        var width = model.Config.HiddenSize;
        if (width != 4 || gradient.Length != 12) throw new InvalidOperationException("Unexpected tiny head shape.");
        if (booleanRate.HasValue) model.ApplyActiveAdamW(1e-5f, HeadRate, booleanRate.Value, Decay, token);
        else model.ApplyActiveAdamW(1e-5f, HeadRate, Decay, token);
        var after = HeadState(model);
        check(model.CompletedUpdates == step && model.CompletedHeadUpdates == next, $"head clocks at update {step}");
        for (var row = 0; row < 3; row++)
        {
            token.ThrowIfCancellationRequested();
            var type = (MarkerQuestionType)row;
            var t = next.For(type);
            var start = row * width;
            if (t == old.For(type))
            {
                for (var k = 0; k < Kinds.Length; k++)
                    if (!EqualBits(before[k].AsSpan(start, width), after[k].AsSpan(start, width)))
                        throw new ArithmeticException($"Inactive {type} {Kinds[k]} changed at step {step}.");
                check(true, $"{type} inactive weights and moments unchanged at update {step}");
                continue;
            }
            float rate = type == MarkerQuestionType.Boolean ? booleanRate ?? HeadRate : HeadRate;
            for (var i = start; i < start + width; i++)
            {
                double g = gradient[i];
                double m = 0.9f * before[1][i] + (1 - 0.9f) * g;
                double v = 0.999f * before[2][i] + (1 - 0.999f) * g * g;
                double w = before[0][i] * (1 - rate * Decay) - rate * (m / (1 - Math.Pow(0.9, t))) /
                    (Math.Sqrt(v / (1 - Math.Pow(0.999, t))) + 1e-8);
                FullEncoderOptimizationChecks.Compare([(float)w, (float)m, (float)v],
                    [after[0][i], after[1][i], after[2][i]], $"{type} AdamW clock {t}", token);
            }
            check(true, $"{type} AdamW matches CPU reference at clock {t}");
        }
    }

    private static bool EqualBits(ReadOnlySpan<float> x, ReadOnlySpan<float> y) =>
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(x).SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(y));

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
