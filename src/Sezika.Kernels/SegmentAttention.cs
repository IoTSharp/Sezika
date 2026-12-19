using ILGPU;
using ILGPU.Algorithms;

namespace Sezika.Kernels;

public static partial class PerformanceKernels
{
    // Packed tokens keep their original positions for both rotations. Each pair
    // of bounds contains the absolute [begin, end) of its token's own example.
    public static void SegmentRope(ArrayView<float> q, ArrayView<float> k, ArrayView<int> bounds,
        int rows, int heads, int dimension, float theta, int inverse)
    {
        int i = Grid.GlobalIndex.X, half = dimension / 2;
        if (i >= rows * heads * half) return;
        int pair = i % half, row = i / (heads * half), offset = i / half * dimension + pair;
        int position = row - bounds[2 * row];
        float angle = position * XMath.Pow(theta, -(2f * pair / dimension));
        float cos = XMath.Cos(angle), sin = XMath.Sin(angle);
        if (inverse != 0) sin = -sin;
        float q0 = q[offset], q1 = q[offset + half], k0 = k[offset], k1 = k[offset + half];
        q[offset] = q0 * cos - q1 * sin;
        q[offset + half] = q1 * cos + q0 * sin;
        k[offset] = k0 * cos - k1 * sin;
        k[offset + half] = k1 * cos + k0 * sin;
    }

    // P and dP have shape [heads, totalTokens, width]. Slot zero corresponds
    // to max(segmentStart, query - radius). Unused tail slots are always
    // overwritten before the fixed-width softmax, including on workspace reuse.
    public static void SegmentScores(ArrayView<float> left, ArrayView<float> right, ArrayView<float> output,
        ArrayView<int> bounds, int rows, int heads, int dimension, int width, int radius, int scale)
    {
        int i = Grid.GlobalIndex.X;
        if (i >= heads * rows * width) return;
        int row = i / width % rows, head = i / width / rows;
        int column = XMath.Max(bounds[2 * row], row - radius) + i % width;
        if (column >= bounds[2 * row + 1] || column > row + radius)
        {
            output[i] = scale != 0 ? float.NegativeInfinity : 0f;
            return;
        }

        int a = (row * heads + head) * dimension, b = (column * heads + head) * dimension;
        float sum = 0;
        for (int d = 0; d < dimension; d++) sum += left[a + d] * right[b + d];
        output[i] = scale != 0 ? sum / XMath.Sqrt((float)dimension) : sum;
    }

    // Context and dQ gather across keys. dV and dK gather across queries;
    // each contributing query may have a different left edge for its band.
    public static void SegmentContext(ArrayView<float> matrix, ArrayView<float> vector, ArrayView<float> output,
        ArrayView<int> bounds, int rows, int heads, int dimension, int width, int radius, int transpose, int scale)
    {
        int i = Grid.GlobalIndex.X;
        if (i >= rows * heads * dimension) return;
        int d = i % dimension, head = i / dimension % heads, row = i / (heads * dimension);
        int start = bounds[2 * row], first = XMath.Max(start, row - radius);
        int end = XMath.Min(bounds[2 * row + 1], row + radius + 1);
        float sum = 0;
        for (int j = first; j < end; j++)
        {
            int index = transpose != 0
                ? (head * rows + j) * width + (row - XMath.Max(start, j - radius))
                : (head * rows + row) * width + (j - first);
            sum += matrix[index] * vector[(j * heads + head) * dimension + d];
        }
        output[i] = scale != 0 ? sum / XMath.Sqrt((float)dimension) : sum;
    }

    // Single long global sequence: a 256-thread group produces a 16x16 tile.
    // Grouping by head avoids transposing the token-major Q/K/V buffers.
    // Keep the scalar reduction order; even partial tiles reach both barriers.
    public static void GlobalScoresTile(ArrayView<float> left, ArrayView<float> right, ArrayView<float> output,
        ArrayView<int> bounds, int rows, int heads, int dimension, int scale)
    {
        var a = SharedMemory.Allocate<float>(256);
        var b = SharedMemory.Allocate<float>(272);
        int x = Group.IdxX % 16, y = Group.IdxX / 16;
        int tiles = (rows + 15) / 16, head = Grid.IdxX / tiles / tiles;
        int row = Grid.IdxX / tiles % tiles * 16 + y, columnBase = Grid.IdxX % tiles * 16;
        float sum = 0;
        for (int start = 0; start < dimension; start += 16)
        {
            int d = start + x;
            a[y * 16 + x] = row < rows && d < dimension ? left[(row * heads + head) * dimension + d] : 0f;
            b[x * 17 + y] = columnBase + y < rows && d < dimension
                ? right[((columnBase + y) * heads + head) * dimension + d] : 0f;
            Group.Barrier();
            int stop = XMath.Min(16, dimension - start);
            for (int j = 0; j < stop; j++) sum += a[y * 16 + j] * b[j * 17 + x];
            Group.Barrier();
        }
        int column = columnBase + x;
        if (row >= rows || column >= rows) return;
        int i = (head * rows + row) * rows + column;
        if (column < bounds[2 * row] || column >= bounds[2 * row + 1])
            output[i] = scale != 0 ? float.NegativeInfinity : 0f;
        else
            output[i] = scale != 0 ? sum / XMath.Sqrt((float)dimension) : sum;
    }

    public static void GlobalContextTile(ArrayView<float> matrix, ArrayView<float> vector, ArrayView<float> output,
        int rows, int heads, int dimension, int transpose, int scale)
    {
        var a = SharedMemory.Allocate<float>(272);
        var b = SharedMemory.Allocate<float>(256);
        int x = Group.IdxX % 16, y = Group.IdxX / 16;
        int rowTiles = (rows + 15) / 16, dTiles = (dimension + 15) / 16;
        int head = Grid.IdxX / dTiles / rowTiles;
        int rowBase = Grid.IdxX / dTiles % rowTiles * 16, d = Grid.IdxX % dTiles * 16 + x;
        int row = rowBase + y;
        float sum = 0;
        for (int start = 0; start < rows; start += 16)
        {
            if (transpose != 0)
                a[x * 17 + y] = start + y < rows && rowBase + x < rows
                    ? matrix[(head * rows + start + y) * rows + rowBase + x] : 0f;
            else
                a[y * 17 + x] = row < rows && start + x < rows
                    ? matrix[(head * rows + row) * rows + start + x] : 0f;
            b[y * 16 + x] = start + y < rows && d < dimension
                ? vector[((start + y) * heads + head) * dimension + d] : 0f;
            Group.Barrier();
            int stop = XMath.Min(16, rows - start);
            for (int j = 0; j < stop; j++) sum += a[y * 17 + j] * b[j * 16 + x];
            Group.Barrier();
        }
        if (row < rows && d < dimension)
            output[(row * heads + head) * dimension + d] = scale != 0 ? sum / XMath.Sqrt((float)dimension) : sum;
    }
}
