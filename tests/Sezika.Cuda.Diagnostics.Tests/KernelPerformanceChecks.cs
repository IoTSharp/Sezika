using System.Diagnostics;
using K = Sezika.Cuda.CudaKernels.KernelArg;

namespace Sezika.Cuda.Diagnostics.Tests;

/// <summary>Single-segment synthetic operator checks. No model, corpus, or optimizer step.</summary>
internal static class KernelPerformanceChecks
{
    internal static void Run(CudaDevice device, Action<bool, string> check, CancellationToken token, bool tiny)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var profiling = device.ProfilingEnabled;
        device.ProfilingEnabled = false;
        try
        {
            using var forward = new CudaKernels(device, deadline.Token, synchronizeEachLaunch: false);
            using var backward = new CudaEncoderBackwardKernels(device, deadline.Token,
                synchronizeEachLaunch: false, performance: true);
            var probe = new Probe(device, forward, backward, check, deadline.Token);
            Console.WriteLine($"Synthetic kernels GPU={device.Info.Uuid} driver={device.Info.DriverVersion} tiny={tiny}");
            probe.Projection(3, 5, 7, measure: false);
            probe.Attention(5, 2, 4, window: 1, measure: false);
            probe.Attention(5, 2, 4, window: 0, measure: false);
            probe.Attention(65, 2, 18, window: 0, measure: false);
            if (tiny) return;
            probe.Projection(67, 71, 73, measure: false);
            probe.Attention(65, 2, 18, window: 64, measure: false);
            probe.Projection(161, 768, 2304, measure: true);
            probe.Projection(512, 768, 2304, measure: true);
            probe.Attention(1024, 12, 64, window: 0, measure: true);
            probe.Attention(2048, 12, 64, window: 64, measure: true);
            // Exercise the maximum sequence length with a single head. Keeping
            // two dense reference/candidate pairs for all 12 would exceed VRAM.
            probe.Attention(8192, 1, 64, window: 0, measure: true);
            probe.Attention(8192, 1, 64, window: 64, measure: true);
        }
        finally { device.ProfilingEnabled = profiling; }
    }

    private sealed class Probe(CudaDevice device, CudaKernels forward, CudaEncoderBackwardKernels backward,
        Action<bool, string> check, CancellationToken token)
    {
        private CudaDeviceBuffer Buffer(int count)
        {
            token.ThrowIfCancellationRequested();
            var bytes = checked((ulong)count * sizeof(float));
            if (checked(device.OwnedResources.Bytes + bytes) > 1152UL * 1024 * 1024)
                throw new InvalidOperationException("Synthetic kernel fixture exceeds 1152 MiB.");
            return device.Allocate(checked((nuint)bytes));
        }

        private float[] Values(int count, uint seed)
        {
            var values = new float[count];
            for (int i = 0; i < count; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                seed = unchecked(1664525u * seed + 1013904223u);
                values[i] = (seed >> 8) / 16777216f - 0.5f;
            }
            return values;
        }

        private float[] Read(CudaDeviceBuffer buffer, int count)
        {
            token.ThrowIfCancellationRequested();
            var values = new float[count];
            device.CopyFromDevice(values, buffer);
            return values;
        }

        private void Compare(string name, float[] reference, float[] observed, float[]? initial = null,
            bool mixed = false)
        {
            double maximum = 0, error = 0, norm = 0;
            for (int i = 0; i < reference.Length; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                double difference = (double)reference[i] - observed[i];
                double signal = (double)reference[i] - (initial?[i] ?? 0f);
                maximum = Math.Max(maximum, Math.Abs(difference));
                error += difference * difference;
                norm += signal * signal;
            }
            double relative = Math.Sqrt(error / norm);
            // These bounds describe the fixed synthetic inputs only. Nonfinite or zero signals fail.
            check(norm > 0 && double.IsFinite(relative) &&
                (mixed ? maximum > 0 && relative <= 0.002 : maximum <= 2e-5 && relative <= 5e-5),
                $"{name} max_abs={maximum:G6} relative_l2={relative:G6}");
        }

        internal void Projection(int tokens, int input, int output, bool measure)
        {
            Linear("forward", tokens, input, output, 0, measure);
            Linear("dX", tokens, output, input, 1, measure);
            Linear("dW", output, tokens, input, 2, measure);
        }

        private void Linear(string phase, int rows, int shared, int columns, int mode, bool measure)
        {
            var name = $"GEMM {phase} M={rows} K={shared} N={columns}";
            int size = rows * columns;
            using var a = Buffer(rows * shared);
            using var b = Buffer(shared * columns);
            using var baseline = Buffer(size);
            using var candidate = Buffer(size);
            using var half = Buffer(size);
            var left = Values(rows * shared, 17);
            var right = Values(shared * columns, 29);
            device.CopyToDevice(a, left);
            device.CopyToDevice(b, right);
            var initial = Values(size, 41);
            if (mode != 2) Array.Fill(initial, float.NaN);
            device.CopyToDevice(baseline, initial);
            device.CopyToDevice(candidate, initial);
            device.CopyToDevice(half, initial);
            void Old() => backward.Linear(a, b, baseline, rows, shared, columns, mode);
            void New() => backward.RegisterLinear(a, b, candidate, rows, shared, columns, mode);
            void Mixed() => backward.RegisterLinear(a, b, half, rows, shared, columns, mode, true);
            Old();
            New();
            Mixed();
            device.Synchronize();
            var reference = Read(baseline, size);
            var quantized = Read(half, size);
            var offset = mode == 2 ? initial : null;
            Compare(name + " FP32", reference, Read(candidate, size), offset);
            Compare(name + " FP16-input vs FP32", reference, quantized, offset, mixed: true);
            if (!measure)
            {
                // Independent round-trip before the unchanged FP32 kernel checks both operands.
                device.CopyToDevice(a, Array.ConvertAll(left, x => (float)(Half)x));
                device.CopyToDevice(b, Array.ConvertAll(right, x => (float)(Half)x));
                device.CopyToDevice(baseline, initial);
                Old();
                device.Synchronize();
                Compare(name + " FP16-input vs host-rounded", Read(baseline, size), quantized, offset);
                if (rows == 3) Measure(name, Old, New, 1, smoke: true);
                return;
            }
            Measure(name + " register", Old, New, 8);
            Measure(name + " FP16-input vs register FP32", New, Mixed, 8);
        }

        internal void Attention(int rows, int heads, int dimension, int window, bool measure)
        {
            var name = $"Attention rows={rows} heads={heads} dim={dimension} half_window={window}";
            int size = rows * heads * dimension, dense = rows * heads * rows;
            int compact = rows * heads * (window == 0 ? rows : Math.Min(rows, 2 * window + 1));
            using var bounds = Buffer(2 * rows);
            var segments = new int[2 * rows];
            for (int i = 0; i < rows; i++)
            {
                token.ThrowIfCancellationRequested();
                segments[2 * i + 1] = rows;
            }
            device.CopyToDevice(bounds, segments);
            using var q = Buffer(size);
            using var k = Buffer(size);
            using var v = Buffer(size);
            using var dc = Buffer(size);
            device.CopyToDevice(q, Values(size, 47));
            device.CopyToDevice(k, Values(size, 53));
            device.CopyToDevice(v, Values(size, 59));
            device.CopyToDevice(dc, Values(size, 61));
            using var p = Buffer(dense);
            using var dp = Buffer(dense);
            using var compactP = Buffer(compact);
            using var compactDp = Buffer(compact);
            using var context = Buffer(size);
            using var dq = Buffer(size);
            using var dk = Buffer(size);
            using var dv = Buffer(size);
            void OldForward()
            {
                forward.AttentionScores(q, k, p, rows, heads, dimension, window);
                forward.Softmax(p, heads * rows, rows);
                forward.AttentionContext(p, v, context, rows, heads, dimension);
            }
            void OldBackward()
            {
                backward.Run(EncoderBackwardKernel.ContextProbability, dense,
                    [K.View(dc), K.View(v), K.View(dp), K.Int(rows), K.Int(heads), K.Int(dimension)]);
                backward.Run(EncoderBackwardKernel.ContextValue, size,
                    [K.View(p), K.View(dc), K.View(dv), K.Int(rows), K.Int(heads), K.Int(dimension)]);
                backward.Run(EncoderBackwardKernel.Softmax, heads * rows,
                    [K.View(p), K.View(dp), K.Int(heads * rows), K.Int(rows)]);
                backward.Run(EncoderBackwardKernel.AttentionQuery, size,
                    [K.View(dp), K.View(k), K.View(dq), K.Int(rows), K.Int(heads), K.Int(dimension)]);
                backward.Run(EncoderBackwardKernel.AttentionKey, size,
                    [K.View(dp), K.View(q), K.View(dk), K.Int(rows), K.Int(heads), K.Int(dimension)]);
            }
            void NewForward() => backward.SegmentForward(forward, q, k, v, compactP, context, bounds,
                rows, heads, dimension, rows, window);
            void NewBackward() => backward.SegmentBackward(q, k, v, compactP, dc, compactDp, dq, dk, dv,
                bounds, rows, heads, dimension, rows, window);

            OldForward();
            OldBackward();
            device.Synchronize();
            var expectedContext = Read(context, size);
            var expectedQ = Read(dq, size);
            var expectedK = Read(dk, size);
            var expectedV = Read(dv, size);
            // Do not let an unwritten candidate tail inherit the baseline values.
            var poison = new float[size];
            Array.Fill(poison, float.NaN);
            device.CopyToDevice(context, poison);
            device.CopyToDevice(dq, poison);
            device.CopyToDevice(dk, poison);
            device.CopyToDevice(dv, poison);
            NewForward();
            NewBackward();
            device.Synchronize();
            Compare(name + " context", expectedContext, Read(context, size));
            Compare(name + " dQ", expectedQ, Read(dq, size));
            Compare(name + " dK", expectedK, Read(dk, size));
            Compare(name + " dV", expectedV, Read(dv, size));
            if (!measure) return;
            Console.WriteLine($"{name} P+dP bytes baseline={8L * dense} candidate={8L * compact}");
            Measure(name + " forward", OldForward, NewForward, 1);
            Measure(name + " backward", OldBackward, NewBackward, 1);
        }

        // Host elapsed time per operation, including launches and one wait per group. The input
        // and output buffers stay resident. Timing ratios are measurements, never pass criteria.
        private void Measure(string name, Action baseline, Action candidate, int repeats, bool smoke = false)
        {
            int warmups = smoke ? 1 : 3, rounds = smoke ? 1 : 7;
            var old = new double[rounds];
            var current = new double[rounds];
            double Sample(Action action)
            {
                token.ThrowIfCancellationRequested();
                var start = Stopwatch.GetTimestamp();
                for (int i = 0; i < repeats; i++)
                {
                    token.ThrowIfCancellationRequested();
                    action();
                }
                device.Synchronize();
                token.ThrowIfCancellationRequested();
                return Stopwatch.GetElapsedTime(start).TotalMilliseconds / repeats;
            }
            device.Synchronize();
            for (int i = -warmups; i < rounds; i++)
            {
                bool reverse = (i & 1) != 0;
                double first = Sample(reverse ? candidate : baseline);
                double second = Sample(reverse ? baseline : candidate);
                if (i < 0) continue;
                old[i] = reverse ? second : first;
                current[i] = reverse ? first : second;
            }
            if (smoke) return;
            Array.Sort(old);
            Array.Sort(current);
            double a = old[rounds / 2], b = current[rounds / 2];
            Console.WriteLine($"TIMING {name} warmups={warmups} rounds={rounds} repeats={repeats} " +
                $"baseline_ms={a:F6} candidate_ms={b:F6} ratio={a / b:F3}");
        }
    }
}
