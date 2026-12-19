using ILGPU;
using ILGPU.Algorithms;

namespace Sezika.Kernels;

public static partial class PerformanceKernels
{
    // Host validation guarantees 1..8 independent examples, 2..32 unique markers
    // per example and a valid head. Marker indices refer to the packed token rows.
    public static void PackedLoss(ArrayView<float> final, ArrayView<int> markers, ArrayView<float> weights,
        ArrayView<float> target, ArrayView<float> delta, ArrayView<float> loss, ArrayView<int> metadata,
        ArrayView<float> scales, int examples, int hidden)
    {
        int b = Grid.GlobalIndex.X;
        if (b >= examples) return;
        int start = b * 32, end = start + metadata[2 * b], head = metadata[2 * b + 1] * hidden;
        float maximum = -float.MaxValue;
        for (int c = start; c < end; c++)
        {
            float sum = 0;
            for (int d = 0; d < hidden; d++) sum += final[markers[c] * hidden + d] * weights[head + d];
            delta[c] = sum;
            maximum = XMath.Max(maximum, sum);
        }
        float normalizer = 0, reference = 0;
        for (int c = start; c < end; c++)
        {
            reference += target[c] * delta[c];
            delta[c] = XMath.Exp(delta[c] - maximum);
            normalizer += delta[c];
        }
        loss[b] = maximum + XMath.Log(normalizer) - reference;
        // Scale once for both gradient branches. The denominator is the original
        // logical batch size, including examples in any other physical groups.
        for (int c = start; c < end; c++)
            delta[c] = (delta[c] / normalizer - target[c]) * scales[b];
    }

    public static void PackedInput(ArrayView<int> markerByRow, ArrayView<int> metadata,
        ArrayView<float> weights, ArrayView<float> delta, ArrayView<float> gradient, int rows, int hidden)
    {
        int i = Grid.GlobalIndex.X;
        if (i >= rows * hidden) return;
        int c = markerByRow[i / hidden];
        gradient[i] = c < 0 ? 0f : delta[c] * weights[metadata[2 * (c / 32) + 1] * hidden + i % hidden];
    }

    public static void PackedWeight(ArrayView<float> final, ArrayView<int> markers, ArrayView<int> metadata,
        ArrayView<float> delta, ArrayView<float> gradient, int examples, int hidden)
    {
        int i = Grid.GlobalIndex.X;
        if (i >= 3 * hidden) return;
        float value = gradient[i];
        for (int b = 0; b < examples; b++)
        {
            if (metadata[2 * b + 1] != i / hidden) continue;
            float sum = 0;
            for (int c = 32 * b; c < 32 * b + metadata[2 * b]; c++)
                sum += delta[c] * final[markers[c] * hidden + i % hidden];
            value += sum;
        }
        gradient[i] = value;
    }
}
