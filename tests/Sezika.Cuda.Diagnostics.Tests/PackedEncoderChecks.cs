namespace Sezika.Cuda.Diagnostics.Tests;

internal static class PackedEncoderChecks
{
    internal static void CheckLayout(Action<bool, string> check)
    {
        var config = new ModernBertConfig
        {
            VocabularySize = 256000, HiddenSize = 768, IntermediateSize = 1152,
            LayerCount = 22, HeadCount = 12, MaxTokens = 8192
        };
        const ulong budget = 256UL << 20;
        const int scores = 12 * 256 * 256;
        const ulong tape = 12_189_696; // 7 hidden vectors, 3 intermediate vectors and P.
        ActivationLayout Plan(int n, ulong bytes, int shortRows = 256) =>
            ActivationLayout.Create(config, n, 12 * n * n, bytes, shortRows);
        var large = Plan(2727, budget);
        check(Plan(2727, budget, 0).Count == 1 && Plan(256, budget).FullSlots == 22,
            "legacy serial high-water behavior and full short frame");
        check(large.FullSlots == 1 && large.ShortSlots == 21 && large.ExtraBytes == 21 * tape,
            "21 compact slots fit without exceeding 256 MiB");
        check(large.Available(256, scores) == 22 && large.Available(257, scores) == 1 &&
            large.Available(256, scores + 1) == 1 && large.Available(2, 48) == 22,
            "both capacities gate access on every shape change");
        check(Plan(8192, 0).Count == 1 && Plan(8192, tape - 1).Count == 1 &&
            Plan(8192, tape).Count == 2, "budget boundary never consumes partial storage");
        var mixed = Plan(1024, 2 * 4UL * (8832 * 1024 + 12 * 1024 * 1024) + tape);
        check(mixed.FullSlots == 3 && mixed.Count == 4 && mixed.Available(1024, 12 * 1024 * 1024) == 3,
            "original full slots are preserved when adding a short slot");
        var frame = CudaFullEncoderTrainer.SerialFrameReservation(config, 2727);
        check(Plan(2727, (6000UL << 20) - 4_911_071_236UL - frame).ShortSlots == 14,
            "serial prefix respects conservative frame reservation and total byte cap");
    }

    internal static void Run(CudaDevice gpu, Action<bool, string> check, CancellationToken token, bool tiny)
    {
        var (config, weights, head) = FullEncoderOptimizationChecks.Fixture(token);
        const ulong limit = 64UL * 1024 * 1024;
        FullEncoderExample[] batch =
        [
            new([1,2,1,3], [3,0,1], MarkerQuestionType.Choice, [0.1f,0.7f,0.2f]),
            new([3,2,1], [2,1], MarkerQuestionType.Boolean, [0.8f,0.2f]),
            new([2,1,3,4], [0,2], MarkerQuestionType.Score, [0.3f,0.7f]),
            new([5,1,3], [1,2], MarkerQuestionType.Choice, [0.4f,0.6f]),
        ];
        float[] scales = [1f/6, 2.5f, 0.45f, 1.75f];
        if (tiny) { batch = batch[..2]; scales = scales[..2]; }
        using var reference = new CudaFullEncoderTrainer(gpu, config, weights, head, limit, token);
        using var trial = new CudaFullEncoderTrainer(gpu, config, weights, head, limit, token, true, 4, new());
        CompareStep(reference, trial, batch, scales, 1, 0, check, token);
        check(trial.LayerSynchronizationCount < reference.LayerSynchronizationCount,
            $"layer fences reference={reference.LayerSynchronizationCount} trial={trial.LayerSynchronizationCount}");
        // Exercise transfers on every pass, including once the embedding moments
        // are nonzero. Compare all three tensors for each parameter bit for bit.
        using var resident = new CudaFullEncoderTrainer(gpu, config, weights, head, limit, token, true, 4, new());
        using var staged = new CudaFullEncoderTrainer(gpu, config, weights, head, limit, token, true, 4,
            new(StageMomentsFrom: 2));
        for (int i = 0; i < (tiny ? 2 : 4); i++)
        {
            token.ThrowIfCancellationRequested();
            CompareStep(resident, staged, batch, scales, 1, 0, check, token, bothExperimental: true);
            foreach (var p in resident.Parameters)
            foreach (var kind in new[] { FullEncoderStateKind.Weight, FullEncoderStateKind.FirstMoment, FullEncoderStateKind.SecondMoment })
            {
                token.ThrowIfCancellationRequested();
                var a = resident.ReadState(p.Name, kind);
                var b = staged.ReadState(p.Name, kind);
                if (!System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan())
                    .SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(b.AsSpan())))
                    throw new InvalidDataException($"Staged {kind} differs for {p.Name}.");
            }
            check(staged.StagedMomentBytes == 8L * (i + 1) * config.HiddenSize * config.VocabularySize,
                $"staged moments and all updated parameters match resident bits after update {i+1}");
        }
        // A four-token sample forces the large frame. Only the two-token
        // sample can use the one extra 400-byte tape in this two-layer fixture.
        using (var serial = new CudaFullEncoderTrainer(gpu, config, weights, head, limit, token, true, 4,
            new(GroupSize: 1, ExtraActivationBytes: 400)))
        using (var cached = new CudaFullEncoderTrainer(gpu, config, weights, head, limit, token, true, 4,
            new(GroupSize: 1, ExtraActivationBytes: 400, ShortCacheRows: 2)))
        {
            FullEncoderExample two = new([1,1], [1,0], MarkerQuestionType.Boolean, [1,0]);
            CompareStep(serial, cached, [batch[0], two, batch[0]], [1, 0.5f, 1], 3, 2, check, token,
                bothExperimental: true, exact: true);
            check(cached.WorkspaceGeneration == 1 && serial.ReplayedLayers == 3,
                "serial 4/2/4 shapes reuse the frame and skip one replay");
        }
        // Descending lengths must retain the first sample's score width.
        // Token IDs repeat both within and across the two examples.
        using (var serial = new CudaFullEncoderTrainer(gpu, config, weights, head, limit, token, true, 4,
            new(GroupSize: 1)))
        using (var ordered = new CudaFullEncoderTrainer(gpu, config, weights, head, limit, token, true, 4,
            new(ShortCacheRows: 7, OrderedGroups: true)))
        {
            CompareStep(serial, ordered, [batch[0], batch[1]], [scales[0], scales[1]], 1, 0, check, token,
                bothExperimental: true, exact: true);
            if (!tiny)
            {
                // 3+4 fits exactly, 4+4 must split, then 4+3 fits again.
                CompareStep(serial, ordered, [batch[1], batch[0], batch[2], batch[3]], [1, 2, 0.45f, 1.75f],
                    2, 0, check, token, bothExperimental: true, exact: true);
                FullEncoderExample two = new([1,1], [1,0], MarkerQuestionType.Boolean, [1,0]);
                CompareStep(serial, ordered, [batch[0], two, batch[0]], [1, 0.5f, 1],
                    3, 0, check, token, bothExperimental: true, exact: true);
            }
        }
        if (tiny) return;

        // Cross the single-example tiled attention threshold and K tile
        // boundaries, comparing with a packed 192-row segmented launch.
        var longer = config with { MaxTokens = 66 };
        using (var serial = new CudaFullEncoderTrainer(gpu, longer, weights, head, limit, token, true, 4,
            new(GroupSize: 1)))
        using (var ordered = new CudaFullEncoderTrainer(gpu, longer, weights, head, limit, token, true, 4,
            new(ShortCacheRows: 192, OrderedGroups: true)))
        {
            FullEncoderExample Stretch(FullEncoderExample sample, int size) =>
                sample with { Ids = [.. sample.Ids, .. Enumerable.Repeat(2, size - sample.Ids.Length)] };
            CompareStep(serial, ordered, [Stretch(batch[0],66), Stretch(batch[1],62), Stretch(batch[3],64)],
                [1f/6, 2.5f, 1.75f], 1, 0, check, token, bothExperimental: true, exact: true);
        }

        // The reused frame now has a shorter stride and fewer active heads.
        CompareStep(reference, trial, [batch[1], batch[3]], [1, 0.2f], 1, 0, check, token);
        var e = batch[0];
        var old = reference.Evaluate(e.Ids, e.Markers, e.Type, e.Target, token);
        var current = trial.Evaluate(e.Ids, e.Markers, e.Type, e.Target, token);
        FullEncoderOptimizationChecks.Compare(old.Probabilities, current.Probabilities, "evaluation", token);
        check(Math.Abs(old.Loss - current.Loss) < 2e-5, "evaluation after packed frame reuse");

        // A zero extra budget still reuses the final layer. Two-token and
        // four-token examples must be processed in separate groups.
        using var baseline = new CudaFullEncoderTrainer(gpu, config, weights, head, limit, token);
        using var partial = new CudaFullEncoderTrainer(gpu, config, weights, head, limit, token, true, 4,
            new(ExtraActivationBytes: 0));
        FullEncoderExample shortOne = new([1,1], [1,0], MarkerQuestionType.Boolean, [1,0]);
        CompareStep(baseline, partial, [e, shortOne, batch[2]], [0.25f, 1, 2], 2, 2, check, token);
        CompareStep(baseline, partial, Enumerable.Repeat(e, 9).ToArray(),
            Enumerable.Repeat(1f/6, 9).ToArray(), 2, 2, check, token);
        var single = baseline.BackwardWeighted(e.Ids, e.Markers, e.Type, e.Target, 0.25f, 30, token);
        var packed = partial.BackwardWeighted(e.Ids, e.Markers, e.Type, e.Target, 0.25f, 30, token);
        check(Math.Abs(single.Loss - packed.Loss) < 2e-5, "weighted single-example loss");
        CompareParameters(baseline, partial, true, token);

        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(token);
        bool cancelled = false;
        try { trial.BackwardBatch(batch, 30, interrupted.Token, (_, _) => interrupted.Cancel()); }
        catch (OperationCanceledException) when (interrupted.IsCancellationRequested) { cancelled = true; }
        bool rejected = false;
        try { trial.ApplyActiveAdamW(1e-5f, 1e-3f, cancellationToken: token); }
        catch (InvalidOperationException) { rejected = true; }
        check(cancelled && rejected && trial.CompletedUpdates == 2, "cancelled packed gradient cannot be applied");
        // A four-token singleton needs more scores than three two-token examples,
        // while the latter need more token rows. Once both fit, do not churn frames.
        using var variable = new CudaFullEncoderTrainer(gpu, config, weights, head, limit, token, true, 4, new());
        foreach (var examples in new FullEncoderExample[][] { [e], [shortOne, shortOne, shortOne], [e] })
        {
            token.ThrowIfCancellationRequested();
            variable.BackwardBatch(examples, 30, token);
            variable.DiscardBatchGradient();
        }
        check(variable.WorkspaceGeneration == 2, "alternating token and score peaks reuse one retained workspace");
    }

    private static void CompareStep(CudaFullEncoderTrainer reference, CudaFullEncoderTrainer trial,
        FullEncoderExample[] batch, float[] scales, int groups, int replays, Action<bool,string> check, CancellationToken token,
        bool bothExperimental = false, bool exact = false)
    {
        var before = trial.PhysicalGroups;
        var replay = trial.ReplayedLayers;
        var expected = reference.BackwardWeightedBatch(batch, scales, 30, token);
        int progress = 0;
        var current = trial.BackwardWeightedBatch(batch, scales, 30, token, (done, total) =>
        {
            if (done != ++progress || total != batch.Length) throw new InvalidOperationException("Bad progress.");
        });
        check(expected.TokenCount == current.TokenCount && expected.CandidateCount == current.CandidateCount &&
            progress == batch.Length &&
            expected.BackwardManifestSha256 == (bothExperimental ? EncoderExperiment.Manifest : CudaFullEncoderTrainer.BackwardManifestSha256) &&
            current.BackwardManifestSha256 == EncoderExperiment.Manifest &&
            Math.Abs(expected.Loss - current.Loss) < 2e-6 && trial.PhysicalGroups - before == groups &&
            trial.ReplayedLayers - replay == replays,
            $"weighted batch={batch.Length} groups={trial.PhysicalGroups-before} replays={trial.ReplayedLayers-replay} loss={current.Loss:R} reference={expected.Loss:R}");
        if (exact && expected.Loss != current.Loss) throw new InvalidDataException("Serial loss differs.");
        CompareParameters(reference, trial, true, token, exact);
        reference.ApplyActiveAdamW(1e-5f, 1e-3f, cancellationToken: token);
        trial.ApplyActiveAdamW(1e-5f, 1e-3f, cancellationToken: token);
        CompareParameters(reference, trial, false, token, exact);
        check(reference.CompletedUpdates == trial.CompletedUpdates && reference.CompletedHeadUpdates == trial.CompletedHeadUpdates,
            "all parameter gradients, weights, AdamW moments and active clocks agree");
    }

    private static void CompareParameters(CudaFullEncoderTrainer reference, CudaFullEncoderTrainer trial,
        bool gradients, CancellationToken token, bool exact = false)
    {
        void Compare(float[] a, float[] b, string name)
        {
            FullEncoderOptimizationChecks.Compare(a, b, name, token);
            if (exact && !System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan())
                .SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(b.AsSpan())))
                throw new InvalidDataException($"Serial bits differ for {name}.");
        }
        foreach (var p in reference.Parameters)
        {
            token.ThrowIfCancellationRequested();
            if (gradients)
                Compare(reference.ReadParameter(p.Name, true), trial.ReadParameter(p.Name, true), p.Name + " gradient");
            else
                foreach (var kind in new[] { FullEncoderStateKind.Weight, FullEncoderStateKind.FirstMoment, FullEncoderStateKind.SecondMoment })
                    Compare(reference.ReadState(p.Name, kind), trial.ReadState(p.Name, kind), p.Name + " " + kind);
        }
    }
}
