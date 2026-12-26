using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using K = Sezika.Cuda.CudaKernels.KernelArg;

namespace Sezika.Cuda;

// Only diagnostic assemblies can opt in. No public trainer or resume path
// silently changes the frozen kernel set, arithmetic, or accumulation order.
internal sealed record EncoderExperiment(int GroupSize = 8, ulong ExtraActivationBytes = 256UL * 1024 * 1024,
    bool HalfInputs = false, int GlobalHeadChunk = 0, bool TrimLongWorkspace = false, int StageMomentsFrom = 0,
    int ShortCacheRows = 0, bool OrderedGroups = false, bool AdaptiveActivations = false)
{
    internal static readonly string Source = Combine(CudaEncoderBackwardKernels.SourceSha256, GeneratedPerformance.SourceSha256);
    internal static readonly string Manifest = Combine(CudaEncoderBackwardKernels.ManifestSha256, GeneratedPerformance.ManifestSha256);

    private static string Combine(string baseline, string extension) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(baseline + "\n" + extension)));
}

public sealed partial class CudaFullEncoderTrainer
{
    private readonly EncoderExperiment? _experiment;
    internal long ReplayedLayers { get; private set; }
    internal long PhysicalGroups { get; private set; }
    internal long StagedMomentBytes { get; private set; }

    // Contiguous token and per-example dictionary views. In the ordered path
    // each parameter receives one add per example, on the same stream.
    private readonly record struct ReductionSlice(int First, int Rows, int UniqueStart, int UniqueCount);

    // An isolated long-input probe can park the two largest optimizer tensors
    // in host memory. Neither tensor is read by reverse mode. Restore the exact
    // bits before returning the gradient. AdamW still runs entirely on the GPU.
    private FullEncoderGradientResult WithStagedMoments(FullEncoderExample[] examples, float[]? weights,
        float lossWeight, int seconds, CancellationToken token, Stopwatch watch, bool isBatch, Action<int,int>? progress)
    {
        int length = _embedding.Info.Elements;
        if (length > 200_000_000 || !ReferenceEquals(_parameters[0], _embedding))
            throw new InvalidOperationException("Embedding staging identity or host memory limit.");
        int a = _owned.IndexOf(_embedding.First), b = _owned.IndexOf(_embedding.Second);
        if (a < 0 || b < 0 || a == b || a >= _workspaceStart || b >= _workspaceStart)
            throw new InvalidOperationException("Missing resident moment buffers.");
        Check(token, watch, seconds);
        var first = new float[length];
        var second = new float[length];
        try
        {
            _device.CopyFromDevice(first, _embedding.First);
            CheckDeadline(token, watch, seconds);
            _device.CopyFromDevice(second, _embedding.Second);
            _embedding.First.Dispose();
            _embedding.Second.Dispose();
            Check(token, watch, seconds);
            var result = ComputePacked(examples,weights,lossWeight,seconds,token,watch,isBatch,progress);
            // ComputePacked has drained the stream by reading back the loss.
            ReleaseWorkspace();
            CudaDeviceBuffer RestoreBuffer(int slot, float[] source)
            {
                Check(token, watch, seconds);
                var buffer = Allocate(length);
                // Keep the permanent allocation prefix contiguous for the next frame.
                _owned[slot] = buffer;
                _owned.RemoveAt(_owned.Count-1);
                _device.CopyToDevice(buffer, source);
                return buffer;
            }
            _parameters[0] = _embedding = _embedding with
            {
                First = RestoreBuffer(a, first),
                Second = RestoreBuffer(b, second)
            };
            StagedMomentBytes += 2L * sizeof(float) * length;
            Check(token, watch, seconds);
            return result;
        }
        finally
        {
            Array.Clear(first);
            Array.Clear(second);
        }
    }

    private FullEncoderGradientResult ComputePacked(FullEncoderExample[] examples, float[]? weights, float lossWeight,
        int seconds, CancellationToken token, Stopwatch watch, bool isBatch, Action<int,int>? progress)
    {
        int tokens = 0, candidates = 0, active = 0;
        var trial = _experiment!;
        var packedLosses = _packedLosses ?? throw new InvalidOperationException("Packed loss storage is unavailable.");
        var hostLosses = new float[examples.Length];
        // Bind each scale before sorting. Keep the logical batch, update clocks and
        // count denominator intact. Progress counts completed samples, not source indices.
        var samples = new (FullEncoderExample Example, float Weight, int Order)[examples.Length];
        for (int i = 0; i < examples.Length; i++)
        {
            CheckDeadline(token, watch, seconds);
            var e = examples[i] ?? throw new ArgumentException("Missing packed example.", nameof(examples));
            if (e.Ids is not { Length: >= 2 and <= 8192 } || e.Markers is not { Length: >= 2 and <= 32 } ||
                e.Target is null || e.Target.Length != e.Markers.Length)
                throw new ArgumentException("Invalid packed example dimensions.", nameof(examples));
            e = new((int[])e.Ids.Clone(), (int[])e.Markers.Clone(), e.Type, (float[])e.Target.Clone());
            ValidateExample(e.Ids, e.Markers, e.Type, e.Target);
            samples[i] = (e, weights?[i] ?? lossWeight, i);
            tokens += e.Ids.Length;
            candidates += e.Markers.Length;
            active |= 1 << (int)e.Type;
        }
        if (trial.GroupSize > 1 && !trial.OrderedGroups)
            Array.Sort(samples, static (x,y) => x.Example.Ids.Length == y.Example.Ids.Length
                ? x.Order.CompareTo(y.Order) : x.Example.Ids.Length.CompareTo(y.Example.Ids.Length));

        // A long outlier can keep the entire activation budget in one score
        // matrix for the rest of a stage. Release only at a batch boundary,
        // with a 2:1 length gap, never between groups of the same batch.
        if (trial.TrimLongWorkspace && _frame is { } previous &&
            previous.ScoreCapacity >= (long)Config.HeadCount * 2048 * 2048 &&
            samples.All(s => s.Example.Ids.Length <= 1024))
        {
            Check(token, watch, seconds);
            _device.Synchronize();
            ReleaseWorkspace();
        }

        int groupRows = trial.OrderedGroups && trial.ShortCacheRows > 0 ? trial.ShortCacheRows : 2048;
        double loss = 0;
        int lossOffset = 0;
        for (int first = 0; first < samples.Length;)
        {
            Check(token, watch, seconds);
            int shortest = samples[first].Example.Ids.Length;
            int end = first + 1, rows = shortest, longest = shortest;
            // A single long input always keeps its full length. Near lengths share
            // token-wise kernels with at most 50% extra global score width.
            var fixedBytes = _device.OwnedResources.Bytes - (_frame?.AllocatedBytes ?? 0);
            for (; end < samples.Length && end - first < trial.GroupSize; end++)
            {
                int next = samples[end].Example.Ids.Length;
                int min = Math.Min(shortest, next), max = Math.Max(longest, next);
                if (2 * max > 3 * min || rows + next > groupRows) break;
                long scores = (long)Config.HeadCount * (rows + next) * max;
                if (scores > int.MaxValue || Frame.Required(Config, rows + next, scores, true) > _maximumBytes - fixedBytes)
                    break;
                rows += next;
                shortest = min;
                longest = max;
            }
            var f = Workspace(rows, longest);
            int count = end - first;
            var ids = new int[rows];
            var bounds = new int[2 * rows];
            var byRow = new int[rows];
            Array.Fill(byRow, -1);
            var markers = new int[32 * count];
            var targets = new float[32 * count];
            var meta = new int[2 * count];
            var scales = new float[count];
            ReductionSlice[] slices = trial.OrderedGroups && count > 1 ? new ReductionSlice[count] : [];
            int[]? orderedUnique = slices.Length == 0 ? null : new int[rows];
            int uniqueCount = 0;
            int offset = 0;
            for (int b = 0; b < count; b++)
            {
                CheckDeadline(token, watch, seconds);
                var (example, weight, _) = samples[first + b];
                example.Ids.CopyTo(ids, offset);
                if (orderedUnique != null)
                {
                    // Repeated IDs within a sample share a work item. Repeated
                    // IDs across samples require separate FP32 gradient adds.
                    var local = example.Ids.Distinct().Order().ToArray();
                    local.CopyTo(orderedUnique, uniqueCount);
                    slices[b] = new(offset, example.Ids.Length, uniqueCount, local.Length);
                    uniqueCount += local.Length;
                }
                example.Target.CopyTo(targets, 32 * b);
                scales[b] = weight / samples.Length;
                meta[2*b] = example.Markers.Length;
                meta[2*b+1] = (int)example.Type;
                int stop = offset + example.Ids.Length;
                for (int r = offset; r < stop; r++)
                {
                    bounds[2*r] = offset;
                    bounds[2*r+1] = stop;
                }
                for (int c = 0; c < example.Markers.Length; c++)
                {
                    int row = offset + example.Markers[c];
                    markers[32*b+c] = row;
                    byRow[row] = 32*b+c;
                }
                offset = stop;
            }
            var unique = orderedUnique ?? ids.Distinct().Order().ToArray();
            if (orderedUnique == null) uniqueCount = unique.Length;
            _device.CopyToDevice(f.Ids, ids);
            _device.CopyToDevice(f.Unique, unique.AsSpan(0, uniqueCount));
            _device.CopyToDevice(f.Bounds!, bounds);
            _device.CopyToDevice(f.MarkerByRow!, byRow);
            _device.CopyToDevice(f.Markers, markers);
            _device.CopyToDevice(f.Target, targets);
            _device.CopyToDevice(f.Metadata!, meta);
            _device.CopyToDevice(f.Scales!, scales);
            int h = Config.HiddenSize;
            _forward.Embedding(f.Ids, _embedding.Weight, f.Raw, rows, h);
            _forward.Norm(f.Raw, _embeddingNorm.Weight, null, f.Boundaries[0], rows, h, Config.NormEpsilon);
            ForwardLayers(f, token, watch, seconds);
            _forward.Norm(f.Boundaries[^1], _finalNorm.Weight, null, f.Final, rows, h, Config.NormEpsilon);
            _backward.Run(EncoderBackwardKernel.PackedLoss, count,
                [K.View(f.Final), K.View(f.Markers), K.View(_head.Weight), K.View(f.Target), K.View(f.Delta),
                 K.FloatSlice(packedLosses, lossOffset, count), K.View(f.Metadata), K.View(f.Scales), K.Int(count), K.Int(h)]);
            _backward.Run(EncoderBackwardKernel.PackedInput, rows * h,
                [K.View(f.MarkerByRow), K.View(f.Metadata), K.View(_head.Weight), K.View(f.Delta),
                 K.View(f.DY), K.Int(rows), K.Int(h)]);
            _backward.Run(EncoderBackwardKernel.PackedWeight, 3 * h,
                [K.View(f.Final), K.View(f.Markers), K.View(f.Metadata), K.View(f.Delta),
                 K.View(_head.Gradient), K.Int(count), K.Int(h)]);
            Reverse(f, uniqueCount, token, watch, seconds, slices);

            PhysicalGroups++;
            lossOffset = checked(lossOffset + count);
            first = end;
        }
        if (lossOffset != examples.Length)
            throw new InvalidDataException("Packed loss slots do not cover the logical batch.");
        // The logical batch owns one blocking readback. Physical groups have
        // already submitted their gradients to the same ordered CUDA stream.
        _device.CopyFromDevice(hostLosses, packedLosses);
        PackedLossReadbacks++;
        Check(token, watch, seconds);
        for (int i = 0; i < samples.Length; i++)
        {
            float value = hostLosses[i];
            if (!float.IsFinite(value) || value < -1e-5f)
                throw new ArithmeticException("Invalid packed GPU soft-label loss.");
            loss += samples[i].Weight * Math.Max(0d, value);
            progress?.Invoke(i + 1, samples.Length);
            CheckDeadline(token, watch, seconds);
        }
        if (!double.IsFinite(loss)) throw new ArithmeticException("Invalid packed loss total.");
        _hasGradient = true;
        _discarded = false;
        _pendingBatch = isBatch;
        _activeMask = active;
        return new(loss / samples.Length, tokens, candidates, _updates, EncoderExperiment.Source, EncoderExperiment.Manifest);
    }
}
