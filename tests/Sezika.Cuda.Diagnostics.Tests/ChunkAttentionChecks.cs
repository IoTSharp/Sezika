using System.Diagnostics;
using K = Sezika.Cuda.CudaKernels.KernelArg;

namespace Sezika.Cuda.Diagnostics.Tests;

/// <summary>Check head offsets and scratch reuse against independent, dense one-head GPU calls.</summary>
internal static class ChunkAttentionChecks
{
    internal static void Run(CudaDevice device, Action<bool, string> check, CancellationToken token, bool tiny)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(tiny ? 30 : 180));
        var profiling = device.ProfilingEnabled;
        device.ProfilingEnabled = false;
        try
        {
            using var forward = new CudaKernels(device, deadline.Token, synchronizeEachLaunch: false);
            using var backward = new CudaEncoderBackwardKernels(device, deadline.Token,
                synchronizeEachLaunch: false, performance: true);
            var probe = new Probe(device, forward, backward, check, deadline.Token,
                tiny ? 65 : 8192, tiny ? 3 : 12, tiny ? 18 : 64, tiny ? 2 : 1);
            Console.WriteLine($"Chunked attention GPU={device.Info.Uuid} driver={device.Info.DriverVersion} tiny={tiny}");
            probe.Compare(0);
            probe.Compare(64);
            if (tiny) probe.Compare(7); // The 65-row fixture has no masked pairs at radius 64.
        }
        finally { device.ProfilingEnabled = profiling; }
    }

    private sealed class Probe(CudaDevice device, CudaKernels forward, CudaEncoderBackwardKernels backward,
        Action<bool, string> check, CancellationToken token, int rows, int heads, int dimension, int chunk)
    {
        private int Size => checked(rows * heads * dimension);
        private const ulong Limit = 1152UL * 1024 * 1024;

        private CudaDeviceBuffer Buffer(int count)
        {
            token.ThrowIfCancellationRequested();
            var bytes = checked((ulong)count * sizeof(float));
            if (checked(device.OwnedResources.Bytes + bytes) > Limit)
                throw new InvalidOperationException("Chunked attention fixture exceeds 1152 MiB.");
            return device.Allocate(checked((nuint)bytes));
        }

        private float[] Values(uint seed)
        {
            var values = new float[Size];
            for (int i = 0; i < values.Length; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                seed = unchecked(1664525u * seed + 1013904223u);
                values[i] = ((seed >> 9) + 0.5f) / 8388608f - 0.5f;
            }
            return values;
        }

        internal void Compare(int window)
        {
            string name = $"Attention rows={rows} heads={heads} dim={dimension} requested_chunk={chunk} half_window={window}";
            Console.WriteLine(name);
            var q = Values(47);
            var k = Values(53);
            var v = Values(59);
            var dc = Values(61);
            var context = new float[Size];
            var dq = new float[Size];
            var dk = new float[Size];
            var dv = new float[Size];
            var before = device.OwnedResources.Bytes;
            Reference(window, q, k, v, dc, context, dq, dk, dv);
            check(device.OwnedResources.Bytes == before, name + " dense reference released before candidate run");
            Candidate(window, q, k, v, dc, context, dq, dk, dv);
            check(device.OwnedResources.Bytes == before, name + " candidate workspace released");
        }

        // The reference only ever sees a dense [rows, dimension] vector for a single head.
        // Pack inputs and scatter results on the host to independently check the GPU stride.
        private void Reference(int window, float[] hostQ, float[] hostK, float[] hostV, float[] hostDc,
            float[] context, float[] dq, float[] dk, float[] dv)
        {
            int size = rows * dimension, dense = rows * rows;
            using var q = Buffer(size);
            using var k = Buffer(size);
            using var v = Buffer(size);
            using var dc = Buffer(size);
            using var p = Buffer(dense);
            using var dp = Buffer(dense);
            using var output = Buffer(size);
            using var query = Buffer(size);
            using var key = Buffer(size);
            using var value = Buffer(size);
            var scratch = new float[size];
            void Transfer(float[] full, CudaDeviceBuffer single, int head, bool read)
            {
                token.ThrowIfCancellationRequested();
                if (read) device.CopyFromDevice(scratch, single);
                for (int row = 0; row < rows; row++)
                {
                    if ((row & 1023) == 0) token.ThrowIfCancellationRequested();
                    var packed = full.AsSpan((row * heads + head) * dimension, dimension);
                    var slice = scratch.AsSpan(row * dimension, dimension);
                    if (read) slice.CopyTo(packed);
                    else packed.CopyTo(slice);
                }
                if (!read) device.CopyToDevice(single, scratch);
            }

            double forwardMs = 0, backwardMs = 0;
            for (int h = 0; h < heads; h++)
            {
                Transfer(hostQ, q, h, false);
                Transfer(hostK, k, h, false);
                Transfer(hostV, v, h, false);
                Transfer(hostDc, dc, h, false);
                device.Synchronize();
                token.ThrowIfCancellationRequested();
                long start = Stopwatch.GetTimestamp();
                forward.AttentionScores(q, k, p, rows, 1, dimension, window);
                forward.Softmax(p, rows, rows);
                forward.AttentionContext(p, v, output, rows, 1, dimension);
                device.Synchronize();
                forwardMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;

                token.ThrowIfCancellationRequested();
                start = Stopwatch.GetTimestamp();
                backward.Run(EncoderBackwardKernel.ContextProbability, dense,
                    [K.View(dc), K.View(v), K.View(dp), K.Int(rows), K.Int(1), K.Int(dimension)]);
                backward.Run(EncoderBackwardKernel.ContextValue, size,
                    [K.View(p), K.View(dc), K.View(value), K.Int(rows), K.Int(1), K.Int(dimension)]);
                backward.Run(EncoderBackwardKernel.Softmax, rows,
                    [K.View(p), K.View(dp), K.Int(rows), K.Int(rows)]);
                backward.Run(EncoderBackwardKernel.AttentionQuery, size,
                    [K.View(dp), K.View(k), K.View(query), K.Int(rows), K.Int(1), K.Int(dimension)]);
                backward.Run(EncoderBackwardKernel.AttentionKey, size,
                    [K.View(dp), K.View(q), K.View(key), K.Int(rows), K.Int(1), K.Int(dimension)]);
                device.Synchronize();
                backwardMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Transfer(context, output, h, true);
                Transfer(dq, query, h, true);
                Transfer(dk, key, h, true);
                Transfer(dv, value, h, true);
                Console.WriteLine($"dense reference head={h + 1}/{heads} half_window={window}");
            }
            Console.WriteLine($"TIMING dense per-head sum heads={heads} half_window={window} " +
                $"forward_ms={forwardMs:F3} backward_ms={backwardMs:F3} owned_bytes={device.OwnedResources.Bytes}");
        }

        private void Candidate(int window, float[] hostQ, float[] hostK, float[] hostV, float[] hostDc,
            float[] context, float[] dq, float[] dk, float[] dv)
        {
            int width = window == 0 ? rows : Math.Min(rows, 2 * window + 1);
            // Only the global tiled kernel chunks heads. Banded local attention
            // keeps all heads in its shorter [head, row, width] workspace.
            int activeHeads = window == 0 ? chunk : heads;
            int compact = checked(activeHeads * rows * width);
            using var bounds = Buffer(2 * rows);
            var segments = new int[2 * rows];
            for (int i = 0; i < rows; i++)
            {
                token.ThrowIfCancellationRequested();
                segments[2 * i + 1] = rows;
            }
            device.CopyToDevice(bounds, segments);
            using var q = Buffer(Size);
            using var k = Buffer(Size);
            using var v = Buffer(Size);
            using var dc = Buffer(Size);
            using var p = Buffer(compact);
            using var dp = Buffer(compact);
            using var output = Buffer(Size);
            using var query = Buffer(Size);
            using var key = Buffer(Size);
            using var value = Buffer(Size);
            device.CopyToDevice(q, hostQ);
            device.CopyToDevice(k, hostK);
            device.CopyToDevice(v, hostV);
            device.CopyToDevice(dc, hostDc);
            var scratch = new float[Size];
            Array.Fill(scratch, float.NaN); // Unwritten heads or partial tiles must fail the comparison.
            device.CopyToDevice(output, scratch);
            device.CopyToDevice(query, scratch);
            device.CopyToDevice(key, scratch);
            device.CopyToDevice(value, scratch);
            device.Synchronize();
            token.ThrowIfCancellationRequested();
            long start = Stopwatch.GetTimestamp();
            backward.SegmentForward(forward, q, k, v, p, output, bounds,
                rows, heads, dimension, rows, window, headChunk: chunk, token: token);
            device.Synchronize();
            double forwardMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            token.ThrowIfCancellationRequested();
            start = Stopwatch.GetTimestamp();
            backward.SegmentBackward(q, k, v, p, dc, dp, query, key, value, bounds,
                rows, heads, dimension, rows, window, headChunk: chunk, forward: forward, token: token);
            device.Synchronize();
            double backwardMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Console.WriteLine($"TIMING candidate single pass heads={heads} active_heads={activeHeads} half_window={window} " +
                $"forward_ms={forwardMs:F3} backward_ms={backwardMs:F3} owned_bytes={device.OwnedResources.Bytes} " +
                $"P+dP_bytes={8L * compact} dense_all_heads_bytes={8L * rows * heads * rows}");

            void Verify(string phase, float[] expected, CudaDeviceBuffer actual)
            {
                token.ThrowIfCancellationRequested();
                device.CopyFromDevice(scratch, actual);
                double max = 0, error = 0, norm = 0;
                for (int i = 0; i < expected.Length; i++)
                {
                    if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                    double signal = expected[i], difference = signal - scratch[i];
                    max = Math.Max(max, Math.Abs(difference));
                    error += difference * difference;
                    norm += signal * signal;
                }
                double relative = Math.Sqrt(error / norm);
                check(norm > 0 && double.IsFinite(relative) && max <= 2e-5 && relative <= 5e-5,
                    $"candidate {phase} n={expected.Length} half_window={window} max_abs={max:G6} relative_l2={relative:G6}");
            }
            Verify("context", context, output);
            Verify("dQ", dq, query);
            Verify("dK", dk, key);
            Verify("dV", dv, value);
        }
    }
}
