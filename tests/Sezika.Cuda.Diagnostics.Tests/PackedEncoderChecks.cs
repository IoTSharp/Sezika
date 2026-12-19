namespace Sezika.Cuda.Diagnostics.Tests;

internal static class PackedEncoderChecks
{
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
        if (tiny) return;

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
        bool bothExperimental = false)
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
        CompareParameters(reference, trial, true, token);
        reference.ApplyActiveAdamW(1e-5f, 1e-3f, cancellationToken: token);
        trial.ApplyActiveAdamW(1e-5f, 1e-3f, cancellationToken: token);
        CompareParameters(reference, trial, false, token);
        check(reference.CompletedUpdates == trial.CompletedUpdates && reference.CompletedHeadUpdates == trial.CompletedHeadUpdates,
            "all parameter gradients, weights, AdamW moments and active clocks agree");
    }

    private static void CompareParameters(CudaFullEncoderTrainer reference, CudaFullEncoderTrainer trial,
        bool gradients, CancellationToken token)
    {
        foreach (var p in reference.Parameters)
        {
            token.ThrowIfCancellationRequested();
            if (gradients)
                FullEncoderOptimizationChecks.Compare(reference.ReadParameter(p.Name, true),
                    trial.ReadParameter(p.Name, true), p.Name + " gradient", token);
            else
                foreach (var kind in new[] { FullEncoderStateKind.Weight, FullEncoderStateKind.FirstMoment, FullEncoderStateKind.SecondMoment })
                    FullEncoderOptimizationChecks.Compare(reference.ReadState(p.Name, kind), trial.ReadState(p.Name, kind),
                        p.Name + " " + kind, token);
        }
    }
}
