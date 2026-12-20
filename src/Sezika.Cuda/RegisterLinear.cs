using K = Sezika.Cuda.CudaKernels.KernelArg;

namespace Sezika.Cuda;

internal sealed partial class CudaEncoderBackwardKernels
{
    internal void RegisterLinear(CudaDeviceBuffer a, CudaDeviceBuffer b, CudaDeviceBuffer c,
        int rows, int shared, int columns, int mode, bool halfInputs = false, int firstToken = 0)
    {
        // Validate the int indexing, grid Y bound and final padded tile.
        if (rows is < 1 or > 65535 * 64 || shared is < 1 or > int.MaxValue - 15 ||
            columns is < 1 or > int.MaxValue - 63 || mode is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(rows));
        if (firstToken < 0 || (firstToken != 0 && mode != 2))
            throw new ArgumentOutOfRangeException(nameof(firstToken));
        if (a.ByteLength / sizeof(float) < checked((nuint)(rows * shared)) ||
            b.ByteLength / sizeof(float) < checked((nuint)(shared * columns)) ||
            c.ByteLength / sizeof(float) < checked((nuint)(rows * columns)))
            throw new ArgumentException("Register GEMM shape exceeds the supplied buffers.");
        var kernel = halfInputs ? EncoderBackwardKernel.RegisterLinearHalf : EncoderBackwardKernel.RegisterLinear;
        // Mode 2 forms dY^T X. Move both inputs to the same example and
        // preserve the original per-example 16-element K tile boundaries.
        var left = firstToken == 0 ? K.View(a) :
            K.FloatSlice(a, checked(firstToken * rows), checked(shared * rows));
        var right = firstToken == 0 ? K.View(b) :
            K.FloatSlice(b, checked(firstToken * columns), checked(shared * columns));
        Launch(kernel, (uint)((columns + 63) / 64), (uint)((rows + 63) / 64), 16, 16,
            [left, right, K.View(c), K.Int(rows), K.Int(shared), K.Int(columns), K.Int(mode)]);
    }
}
