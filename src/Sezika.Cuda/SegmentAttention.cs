using System.Diagnostics;
using K = Sezika.Cuda.CudaKernels.KernelArg;

namespace Sezika.Cuda;

internal sealed partial class CudaEncoderBackwardKernels
{
    internal void SegmentRope(CudaDeviceBuffer q, CudaDeviceBuffer k, CudaDeviceBuffer bounds,
        int rows, int heads, int dimension, float theta, bool inverse)
    {
        if (rows <= 0 || heads <= 0 || dimension <= 0 || dimension % 2 != 0 || !float.IsFinite(theta) || theta <= 0)
            throw new ArgumentOutOfRangeException(nameof(dimension));
        int count = checked(rows * heads * dimension);
        RequireElements(bounds, checked(rows * 2));
        RequireElements(q, count);
        RequireElements(k, count);
        Run(EncoderBackwardKernel.SegmentRope, count / 2,
            [K.View(q), K.View(k), K.View(bounds), K.Int(rows), K.Int(heads), K.Int(dimension),
             K.Float(theta), K.Int(inverse ? 1 : 0)]);
    }

    // maxLength is the longest actual sequence in this group, not a historical
    // workspace capacity. The trainer constructs bounds from the same lengths.
    // For a chunked global sequence P is scratch, not a saved full probability
    // matrix. Submit each block in stream order before overwriting the scratch.
    internal void SegmentForward(CudaKernels forward, CudaDeviceBuffer q, CudaDeviceBuffer k,
        CudaDeviceBuffer v, CudaDeviceBuffer p, CudaDeviceBuffer context, CudaDeviceBuffer bounds,
        int rows, int heads, int dimension, int maxLength, int window, int headChunk = 0,
        CancellationToken token = default)
    {
        var plan = AttentionShape.Create(rows, heads, dimension, maxLength, window, bounds, headChunk);
        long start = plan.Blocks > 1 ? Stopwatch.GetTimestamp() : 0;
        for (int i = 0; i < plan.Blocks; i++)
        {
            var shape = plan.Block(i, start, token);
            Scores(q, k, p, shape, scale: true);
            forward.Softmax(p, shape.SoftmaxRows, shape.Width);
            Context(p, v, context, shape, transpose: false, scale: false);
        }
    }

    internal void SegmentBackward(CudaDeviceBuffer q, CudaDeviceBuffer k, CudaDeviceBuffer v, CudaDeviceBuffer p,
        CudaDeviceBuffer dc, CudaDeviceBuffer dp, CudaDeviceBuffer dq, CudaDeviceBuffer dk, CudaDeviceBuffer dv,
        CudaDeviceBuffer bounds, int rows, int heads, int dimension, int maxLength, int window,
        int headChunk = 0, CudaKernels? forward = null, CancellationToken token = default)
    {
        var plan = AttentionShape.Create(rows, heads, dimension, maxLength, window, bounds, headChunk);
        if (plan.Blocks > 1)
        {
            ArgumentNullException.ThrowIfNull(forward);
            if (ReferenceEquals(p, dp)) throw new ArgumentException("Distinct P and dP buffers required.", nameof(dp));
            RequireElements(p, plan.Scores);
            RequireElements(dp, plan.Scores);
        }
        long start = plan.Blocks > 1 ? Stopwatch.GetTimestamp() : 0;
        for (int i = 0; i < plan.Blocks; i++)
        {
            var shape = plan.Block(i, start, token);
            if (plan.Blocks > 1)
            {
                // Forward overwrote P on each block. Recreate it from the same
                // rotated Q and K with the original FP32 reduction order.
                Scores(q, k, p, shape, scale: true);
                forward!.Softmax(p, shape.SoftmaxRows, shape.Width);
            }
            Scores(dc, v, dp, shape, scale: false);
            Context(p, dc, dv, shape, transpose: true, scale: false);
            Run(EncoderBackwardKernel.Softmax, shape.SoftmaxRows,
                [K.View(p), K.View(dp), K.Int(shape.SoftmaxRows), K.Int(shape.Width)]);
            Context(dp, k, dq, shape, transpose: false, scale: true);
            Context(dp, q, dk, shape, transpose: true, scale: true);
        }
    }

    private static void RequireElements(CudaDeviceBuffer buffer, int count)
    {
        if (buffer.ByteLength / sizeof(float) < (nuint)count)
            throw new ArgumentException("Attention buffer too short for the requested shape.", nameof(buffer));
    }

    private readonly record struct AttentionShape(int Rows, int Heads, int Dimension, int Width, int Radius,
        int Vectors, CudaDeviceBuffer Bounds, bool Tiled, int ActiveHeads, int FirstHead)
    {
        internal int Blocks => 1 + (Heads - 1) / ActiveHeads;
        internal int SoftmaxRows => checked(ActiveHeads * Rows);
        internal int Scores => checked(SoftmaxRows * Width);

        internal static AttentionShape Create(int rows, int heads, int dimension, int maxLength, int window,
            CudaDeviceBuffer bounds, int headChunk)
        {
            if (rows <= 0 || heads <= 0 || dimension <= 0 || maxLength <= 0 || maxLength > rows ||
                maxLength > ModernBertConfig.MaximumSupportedTokens || window < 0)
                throw new ArgumentOutOfRangeException(nameof(maxLength));
            if (headChunk < 0)
                throw new ArgumentOutOfRangeException(nameof(headChunk));
            RequireElements(bounds, checked(rows * 2));
            int radius = window == 0 ? maxLength : Math.Min(window, maxLength);
            int width = Math.Min(maxLength, radius * 2 + 1);
            bool tiled = window == 0 && rows == maxLength && rows >= 64;
            int active = tiled && headChunk > 0 && headChunk < heads ? headChunk : heads;
            // Model limit: hidden <= 2048, head dimension >= 2. Therefore at
            // most 1024 blocks, each with three forward or seven reverse launches.
            if (active < heads && heads > 1024) throw new ArgumentOutOfRangeException(nameof(heads));
            return new(rows, heads, dimension, width, radius, checked(rows * heads * dimension),
                bounds, tiled, active, 0);
        }

        internal AttentionShape Block(int index, long start, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (ActiveHeads == Heads) return this;
            if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(60))
                throw new TimeoutException("Global attention head submission deadline.");
            int first = checked(index * ActiveHeads);
            return this with { FirstHead = first, ActiveHeads = Math.Min(ActiveHeads, Heads - first) };
        }

        // A vector has a full [token, head, dimension] stride even when the grid
        // addresses only a subset of heads. P and dP instead start at local head 0.
        internal K Vector(CudaDeviceBuffer buffer)
        {
            if (ActiveHeads == Heads) return K.View(buffer);
            int offset = checked(FirstHead * Dimension);
            int span = checked(((Rows - 1) * Heads + ActiveHeads) * Dimension);
            return K.FloatSlice(buffer, offset, span);
        }
    }

    private void Scores(CudaDeviceBuffer left, CudaDeviceBuffer right, CudaDeviceBuffer output,
        AttentionShape s, bool scale)
    {
        RequireElements(left, s.Vectors);
        RequireElements(right, s.Vectors);
        RequireElements(output, s.Scores);
        if (s.Tiled)
        {
            int tiles = (s.Rows + 15) / 16;
            Launch(EncoderBackwardKernel.GlobalScoresTile, checked((uint)(s.ActiveHeads * tiles * tiles)), 1, 256, 1,
                [s.Vector(left), s.Vector(right), K.View(output), K.View(s.Bounds),
                 K.Int(s.Rows), K.Int(s.Heads), K.Int(s.Dimension), K.Int(scale ? 1 : 0)]);
            return;
        }
        Run(EncoderBackwardKernel.SegmentScores, s.Scores,
            [K.View(left), K.View(right), K.View(output), K.View(s.Bounds),
             K.Int(s.Rows), K.Int(s.Heads), K.Int(s.Dimension), K.Int(s.Width), K.Int(s.Radius), K.Int(scale ? 1 : 0)]);
    }

    private void Context(CudaDeviceBuffer matrix, CudaDeviceBuffer vector, CudaDeviceBuffer output,
        AttentionShape s, bool transpose, bool scale)
    {
        RequireElements(matrix, s.Scores);
        RequireElements(vector, s.Vectors);
        RequireElements(output, s.Vectors);
        if (s.Tiled)
        {
            int rowTiles = (s.Rows + 15) / 16, dTiles = (s.Dimension + 15) / 16;
            Launch(EncoderBackwardKernel.GlobalContextTile, checked((uint)(s.ActiveHeads * rowTiles * dTiles)), 1, 256, 1,
                [K.View(matrix), s.Vector(vector), s.Vector(output), K.Int(s.Rows), K.Int(s.Heads), K.Int(s.Dimension),
                 K.Int(transpose ? 1 : 0), K.Int(scale ? 1 : 0)]);
            return;
        }
        Run(EncoderBackwardKernel.SegmentContext, s.Vectors,
            [K.View(matrix), K.View(vector), K.View(output), K.View(s.Bounds),
             K.Int(s.Rows), K.Int(s.Heads), K.Int(s.Dimension), K.Int(s.Width), K.Int(s.Radius),
             K.Int(transpose ? 1 : 0), K.Int(scale ? 1 : 0)]);
    }
}
