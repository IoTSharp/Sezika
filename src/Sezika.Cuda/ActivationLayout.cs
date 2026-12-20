namespace Sezika.Cuda;

// Slot zero belongs to the base frame. Keep every full-size slot the original
// policy could afford. Only spend the remainder on a smaller input shape.
internal readonly record struct ActivationLayout(int FullSlots, int ShortSlots, int ShortRows,
    int ShortScores, ulong ExtraBytes)
{
    internal int Count => FullSlots + ShortSlots;

    internal int Available(int rows, int scores) =>
        rows <= ShortRows && scores <= ShortScores ? Count : FullSlots;

    internal static ActivationLayout Create(ModernBertConfig config, int rows, int scores,
        ulong extraBudget, int shortRows)
    {
        ulong Bytes(int n, int p) => checked(4UL * (ulong)(7L * n * config.HiddenSize +
            3L * n * config.IntermediateSize + p));
        ulong large = Bytes(rows, scores);
        int full = 1 + (int)Math.Min((ulong)(config.LayerCount - 1), extraBudget / large);
        ulong used = (ulong)(full - 1) * large;
        if (shortRows == 0 || rows <= shortRows || full == config.LayerCount)
            return new(full, 0, 0, 0, used);

        int shortScores = checked(config.HeadCount * shortRows * shortRows);
        ulong small = Bytes(shortRows, shortScores);
        int count = (int)Math.Min((ulong)(config.LayerCount - full), (extraBudget - used) / small);
        return new(full, count, shortRows, shortScores, used + (ulong)count * small);
    }
}
