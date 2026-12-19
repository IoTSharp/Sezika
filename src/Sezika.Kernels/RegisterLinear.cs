using System.Runtime.CompilerServices;
using ILGPU;

namespace Sezika.Kernels;

public static partial class PerformanceKernels
{
    // Same three layouts and accumulation contract as TiledLinear. Each 16x16
    // block produces 64x64 outputs, with a 4x4 outer product per thread per k.
    public static void RegisterLinear(ArrayView<float> a, ArrayView<float> b, ArrayView<float> c,
        int rows, int shared, int columns, int mode) =>
        Product(a, b, c, rows, shared, columns, mode, false);

    // Numerical trial only. Round both operands to binary16 on tile load.
    // Global storage, shared memory, FMA and gradient accumulation stay FP32.
    public static void RegisterLinearHalf(ArrayView<float> a, ArrayView<float> b, ArrayView<float> c,
        int rows, int shared, int columns, int mode) =>
        Product(a, b, c, rows, shared, columns, mode, true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Product(ArrayView<float> a, ArrayView<float> b, ArrayView<float> c,
        int rows, int shared, int columns, int mode, bool roundInputs)
    {
        // Two padding words let a transposed warp write a pair of adjacent
        // 16-wide source rows to the even and odd banks, respectively.
        const int pitch = 66;
        var left = SharedMemory.Allocate<float>(16 * pitch);
        var right = SharedMemory.Allocate<float>(16 * pitch);
        int x = Group.IdxX, y = Group.IdxY;
        int rowBase = Grid.IdxY * 64, columnBase = Grid.IdxX * 64;
        int lane = (y % 4) * 16 + x, group = y / 4;
        float c00 = 0, c01 = 0, c02 = 0, c03 = 0;
        float c10 = 0, c11 = 0, c12 = 0, c13 = 0;
        float c20 = 0, c21 = 0, c22 = 0, c23 = 0;
        float c30 = 0, c31 = 0, c32 = 0, c33 = 0;

        for (int start = 0; start < shared; start += 16)
        {
            // Read contiguous strips in the original layout for each mode.
            // Tail threads must still participate in both barriers.
            for (int strip = 0; strip < 4; strip++)
            {
                int offset = y + strip * 16, depth = group + strip * 4;
                int k = start + depth;
                if (mode == 2)
                {
                    int r = rowBase + lane;
                    float v = k < shared && r < rows ? a[k * rows + r] : 0f;
                    left[depth * pitch + lane] = roundInputs ? (float)(ILGPU.Half)v : v;
                }
                else
                {
                    int r = rowBase + offset;
                    float v = r < rows && start + x < shared ? a[r * shared + start + x] : 0f;
                    left[x * pitch + offset] = roundInputs ? (float)(ILGPU.Half)v : v;
                }
                if (mode == 0)
                {
                    int col = columnBase + offset;
                    float v = col < columns && start + x < shared ? b[col * shared + start + x] : 0f;
                    right[x * pitch + offset] = roundInputs ? (float)(ILGPU.Half)v : v;
                }
                else
                {
                    int col = columnBase + lane;
                    float v = k < shared && col < columns ? b[k * columns + col] : 0f;
                    right[depth * pitch + lane] = roundInputs ? (float)(ILGPU.Half)v : v;
                }
            }
            Group.Barrier();
            for (int k = 0; k < 16; k++)
            {
                int i = k * pitch + y, j = k * pitch + x;
                float a0 = left[i], a1 = left[i + 16], a2 = left[i + 32], a3 = left[i + 48];
                float b0 = right[j], b1 = right[j + 16], b2 = right[j + 32], b3 = right[j + 48];
                c00 += a0 * b0; c01 += a0 * b1; c02 += a0 * b2; c03 += a0 * b3;
                c10 += a1 * b0; c11 += a1 * b1; c12 += a1 * b2; c13 += a1 * b3;
                c20 += a2 * b0; c21 += a2 * b1; c22 += a2 * b2; c23 += a2 * b3;
                c30 += a3 * b0; c31 += a3 * b1; c32 += a3 * b2; c33 += a3 * b3;
            }
            Group.Barrier();
        }

        int row = rowBase + y, column = columnBase + x;
        if (row < rows) StoreRow(c, row, column, columns, mode, c00, c01, c02, c03);
        if (row + 16 < rows) StoreRow(c, row + 16, column, columns, mode, c10, c11, c12, c13);
        if (row + 32 < rows) StoreRow(c, row + 32, column, columns, mode, c20, c21, c22, c23);
        if (row + 48 < rows) StoreRow(c, row + 48, column, columns, mode, c30, c31, c32, c33);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRow(ArrayView<float> c, int row, int column, int columns, int mode,
        float a, float b, float d, float e)
    {
        if (column >= columns) return;
        int i = row * columns + column;
        c[i] = mode == 2 ? c[i] + a : a;
        if (column + 16 < columns) c[i + 16] = mode == 2 ? c[i + 16] + b : b;
        if (column + 32 < columns) c[i + 32] = mode == 2 ? c[i + 32] + d : d;
        if (column + 48 < columns) c[i + 48] = mode == 2 ? c[i + 48] + e : e;
    }
}
