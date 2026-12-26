namespace Sezika.Cuda;

// Slot zero belongs to the base frame. Keep every full-size slot the original
// policy could afford. Only spend the remainder on a smaller input shape.
internal readonly record struct ActivationLayout(int FullSlots, int ShortSlots, int ShortRows,
    int ShortScores, ulong ExtraBytes)
{
    internal int Count => FullSlots + ShortSlots;

    internal int Available(int rows, int scores) =>
        rows <= ShortRows && scores <= ShortScores ? Count : FullSlots;

    // Norm, Q/K/V, context, post, norm2, the two up projections, gated output and P.
    internal static ulong SlotBytes(ModernBertConfig config, int rows, int scores) =>
        checked(4UL * (ulong)(7L * rows * config.HiddenSize + 3L * rows * config.IntermediateSize + scores));

    // The base slot remains part of the mandatory frame. The pool contains only
    // additional FP32 slots. Even a completely full frame needs at most L-1.
    internal static int PoolElements(ModernBertConfig config, int rows, int scores, ulong budget) =>
        checked((int)(Math.Min(budget, (ulong)(config.LayerCount - 1) * SlotBytes(config, rows, scores)) / sizeof(float)));

    internal static int PoolSlots(ModernBertConfig config, int rows, int scores, int elements) =>
        1 + (int)Math.Min((ulong)(config.LayerCount - 1),
            checked((ulong)elements * sizeof(float)) / SlotBytes(config, rows, scores));

    internal static ActivationLayout Create(ModernBertConfig config, int rows, int scores,
        ulong extraBudget, int shortRows)
    {
        ulong large = SlotBytes(config, rows, scores);
        int full = 1 + (int)Math.Min((ulong)(config.LayerCount - 1), extraBudget / large);
        ulong used = (ulong)(full - 1) * large;
        if (shortRows == 0 || rows <= shortRows || full == config.LayerCount)
            return new(full, 0, 0, 0, used);

        int shortScores = checked(config.HeadCount * shortRows * shortRows);
        ulong small = SlotBytes(config, shortRows, shortScores);
        int count = (int)Math.Min((ulong)(config.LayerCount - full), (extraBudget - used) / small);
        return new(full, count, shortRows, shortScores, used + (ulong)count * small);
    }
}
