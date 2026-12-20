namespace Sezika.Cuda.Diagnostics.Tests;

// One attention head on synthetic, post-RoPE input. The reference materializes
// P and dP in double. The FP32 candidate retains only two scalars per query
// besides the output, reconstructing the probabilities during the reverse pass.
internal static class OnlineAttentionChecks
{
    private sealed record Input(int Rows, int Dim, int Split, int Radius,
        float[] Q, float[] K, float[] V, float[] DC);
    private sealed record Values<T>(T[] Context, T[] DQ, T[] DK, T[] DV)
    {
        internal static Values<T> Allocate(int size) => new(new T[size], new T[size], new T[size], new T[size]);
    }

    internal static void Run(Action<bool, string> check, CancellationToken token, bool tiny)
    {
        // Run the minimum nontrivial input before touching any larger shape.
        Compare(Fixture(3, 4, 3, 0), 2, "tiny", check, token);
        if (tiny) return;
        Compare(Fixture(37, 18, 37, 0), 16, "global-tail", check, token);
        Compare(Fixture(37, 18, 13, 0), 7, "packed-global", check, token);
        Compare(Fixture(37, 18, 1, 3), 8, "singleton-local", check, token);
        Compare(Fixture(133, 64, 133, 64), 16, "local-64", check, token);
        var wide = Fixture(133, 64, 133, 0);
        Compare(wide, 16, "global-64", check, token);

        // Repeated maxima in different tiles and a 2048-point score range.
        var extreme = Fixture(17, 4, 17, 0);
        Array.Clear(extreme.Q);
        Array.Clear(extreme.K);
        for (int i = 0; i < extreme.Rows; i++)
        {
            extreme.Q[i * 4] = i % 2 == 0 ? 32f : -32f;
            extreme.K[i * 4] = i is 8 or 16 ? 64f : -64f;
        }
        Compare(extreme, 8, "large-logits", check, token);
        CheckNorm(check, token);

        // Rounding only. This is an error probe, not a low-precision kernel.
        var rounded = wide with { Q = RoundBFloat(wide.Q), K = RoundBFloat(wide.K) };
        var original = Dense(wide, token);
        var candidate = Online(rounded, 16, token);
        var delta = Errors(original, candidate, token);
        check(delta.All(double.IsFinite), "finite BF16-rounded Q/K diagnostic");
        Console.WriteLine($"BF16 input sensitivity vs FP64, maxAbs C/dQ/dK/dV={Format(delta)}");
    }

    private static Input Fixture(int rows, int dim, int split, int radius)
    {
        if (rows is < 1 or > 133 || dim is < 1 or > 64 || split < 1 || split > rows || radius is < 0 or > 64)
            throw new ArgumentOutOfRangeException(nameof(rows));
        uint state = 17;
        float[] Vector()
        {
            var data = new float[rows * dim];
            for (int i = 0; i < data.Length; i++)
            {
                state = unchecked(state * 1664525u + 1013904223u);
                data[i] = (state >> 8) / 8388608f - 1;
            }
            return data;
        }
        return new(rows, dim, split, radius, Vector(), Vector(), Vector(), Vector());
    }

    private static Values<double> Dense(Input x, CancellationToken token)
    {
        int n = x.Rows, d = x.Dim;
        var result = Values<double>.Allocate(n * d);
        double[] p = new double[n * n], dp = new double[n * n];
        for (int i = 0; i < n; i++)
        {
            token.ThrowIfCancellationRequested();
            int a = i * d;
            double maximum = double.NegativeInfinity;
            for (int j = 0; j < n; j++)
            {
                int index = i * n + j;
                if ((i < x.Split) != (j < x.Split) || x.Radius > 0 && Math.Abs(i - j) > x.Radius)
                {
                    p[index] = double.NegativeInfinity;
                    continue;
                }
                double dot = 0;
                for (int k = 0; k < d; k++) dot += (double)x.Q[a+k] * x.K[j*d+k];
                p[index] = dot / Math.Sqrt(d);
                maximum = Math.Max(maximum, p[index]);
            }
            double sum = 0;
            for (int j = 0; j < n; j++)
            {
                int index = i * n + j;
                p[index] = Math.Exp(p[index] - maximum);
                sum += p[index];
            }
            double correction = 0;
            for (int j = 0; j < n; j++)
            {
                int index = i * n + j;
                p[index] /= sum;
                for (int k = 0; k < d; k++)
                {
                    result.Context[a+k] += p[index] * x.V[j*d+k];
                    dp[index] += (double)x.DC[a+k] * x.V[j*d+k];
                    result.DV[j*d+k] += p[index] * x.DC[a+k];
                }
                correction += dp[index] * p[index];
            }
            for (int j = 0; j < n; j++)
            {
                int index = i * n + j;
                double ds = p[index] * (dp[index] - correction) / Math.Sqrt(d);
                for (int k = 0; k < d; k++)
                {
                    result.DQ[a+k] += ds * x.K[j*d+k];
                    result.DK[j*d+k] += ds * x.Q[a+k];
                }
            }
        }
        return result;
    }

    private static Values<float> Online(Input x, int tile, CancellationToken token)
    {
        if (tile is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(tile));
        int n = x.Rows, d = x.Dim;
        var result = Values<float>.Allocate(n * d);
        float[] maximum = new float[n], inverse = new float[n], scores = new float[tile];
        float scale = 1f / MathF.Sqrt(d);
        float Dot(float[] left, int a, float[] right, int b)
        {
            float dot = 0;
            for (int k = 0; k < d; k++) dot += left[a+k] * right[b+k];
            return dot;
        }
        for (int pass = 0; pass < 2; pass++)
        for (int i = 0; i < n; i++)
        {
            token.ThrowIfCancellationRequested();
            int a = i * d;
            int radius = x.Radius == 0 ? n : x.Radius;
            int first = Math.Max(i < x.Split ? 0 : x.Split, i - radius);
            int end = Math.Min(i < x.Split ? x.Split : n, i + radius + 1);
            float rowMax = float.NegativeInfinity, sum = 0;
            float correction = pass == 1 ? Dot(x.DC, a, result.Context, a) : 0;
            for (int start = first; start < end; start += tile)
            {
                int stop = Math.Min(end, start + tile);
                if (pass == 0)
                {
                    float next = rowMax;
                    for (int j = start; j < stop; j++)
                    {
                        scores[j-start] = Dot(x.Q, a, x.K, j*d) * scale;
                        next = Math.Max(next, scores[j-start]);
                    }
                    float factor = MathF.Exp(rowMax - next);
                    sum *= factor;
                    for (int k = 0; k < d; k++) result.Context[a+k] *= factor;
                    rowMax = next;
                    for (int j = start; j < stop; j++)
                    {
                        float w = MathF.Exp(scores[j-start] - rowMax);
                        sum += w;
                        for (int k = 0; k < d; k++) result.Context[a+k] += w * x.V[j*d+k];
                    }
                }
                else
                {
                    for (int j = start; j < stop; j++)
                    {
                        int b = j * d;
                        float p = MathF.Exp(Dot(x.Q, a, x.K, b) * scale - maximum[i]) * inverse[i];
                        float ds = p * (Dot(x.DC, a, x.V, b) - correction) * scale;
                        for (int k = 0; k < d; k++)
                        {
                            result.DQ[a+k] += ds * x.K[b+k];
                            result.DK[b+k] += ds * x.Q[a+k];
                            result.DV[b+k] += p * x.DC[a+k];
                        }
                    }
                }
            }
            if (pass == 0)
            {
                maximum[i] = rowMax;
                inverse[i] = 1f / sum;
                for (int k = 0; k < d; k++) result.Context[a+k] *= inverse[i];
            }
        }
        return result;
    }

    private static double[] Errors(Values<double> reference, Values<float> actual, CancellationToken token)
    {
        double Max(double[] a, float[] b)
        {
            token.ThrowIfCancellationRequested();
            double error = 0;
            for (int i = 0; i < a.Length; i++) error = Math.Max(error, Math.Abs(a[i] - b[i]));
            return error;
        }
        return [Max(reference.Context, actual.Context), Max(reference.DQ, actual.DQ),
            Max(reference.DK, actual.DK), Max(reference.DV, actual.DV)];
    }

    private static string Format(double[] delta) => string.Join("/", delta.Select(x => x.ToString("G6")));

    private static void Compare(Input x, int tile, string name, Action<bool, string> check, CancellationToken token)
    {
        var delta = Errors(Dense(x, token), Online(x, tile, token), token);
        check(delta.All(err => double.IsFinite(err) && err <= 5e-5),
            $"{name} n={x.Rows} dim={x.Dim} tile={tile} maxAbs C/dQ/dK/dV={Format(delta)}");
    }

    private static float[] RoundBFloat(float[] source)
    {
        var rounded = new float[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            uint bits = BitConverter.SingleToUInt32Bits(source[i]);
            uint tie = (bits >> 16) & 1u;
            rounded[i] = BitConverter.UInt32BitsToSingle((bits + 0x7fffu + tie) & 0xffff0000u);
        }
        return rounded;
    }

    // Simulate an alternative reduction order before changing any GPU kernel.
    private static void CheckNorm(Action<bool, string> check, CancellationToken token)
    {
        float[] x = Fixture(12, 64, 12, 0).Q;
        float[] Reduce(int lanes)
        {
            var partial = new float[lanes];
            float Sum(bool variance, float mean)
            {
                token.ThrowIfCancellationRequested();
                Array.Clear(partial);
                for (int i = 0; i < x.Length; i++)
                    partial[i % lanes] += variance ? (x[i] - mean) * (x[i] - mean) : x[i];
                for (int step = lanes / 2; step > 0; step /= 2)
                for (int i = 0; i < step; i++) partial[i] += partial[i + step];
                return partial[0];
            }
            float mean = Sum(false, 0) / x.Length;
            float inverse = 1f / MathF.Sqrt(Sum(true, mean) / x.Length + 1e-5f);
            return x.Select(v => (v - mean) * inverse).ToArray();
        }
        var serial = Reduce(1);
        var parallel = Reduce(32);
        var delta = serial.Zip(parallel, (a, b) => Math.Abs(a - b)).ToArray();
        check(delta.Max() <= 5e-5f, $"Norm 768 changed={delta.Count(v => v != 0)}/768 maxAbs={delta.Max():G6}");
    }
}
