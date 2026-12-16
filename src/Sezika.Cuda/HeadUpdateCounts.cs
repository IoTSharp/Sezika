namespace Sezika.Cuda;

/// <summary>One AdamW clock per decision task. A mixed batch advances each represented task once.</summary>
public readonly record struct HeadUpdateCounts(long Choice, long Boolean, long Score)
{
    public void Validate(long completedUpdates)
    {
        FullEncoderUpdateLimit.ValidateRestore(completedUpdates);
        if (Choice < 0 || Choice > completedUpdates || Boolean < 0 || Boolean > completedUpdates ||
            Score < 0 || Score > completedUpdates || Choice + Boolean + Score < completedUpdates)
            throw new InvalidDataException("Head clocks are incompatible with the completed encoder updates.");
    }

    // The physical PTX rows are Choice, Score, Boolean. Use the enum for all row addressing.
    internal long For(MarkerQuestionType type) => type switch
    {
        MarkerQuestionType.Choice => Choice,
        MarkerQuestionType.Boolean => Boolean,
        MarkerQuestionType.Score => Score,
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    internal HeadUpdateCounts Advance(int mask)
    {
        if (mask is < 1 or > 7) throw new InvalidOperationException("Missing or invalid active head mask.");
        long Next(MarkerQuestionType type, long value) =>
            (mask & (1 << (int)type)) == 0 ? value : FullEncoderUpdateLimit.Next(value);
        return new(Next(MarkerQuestionType.Choice, Choice), Next(MarkerQuestionType.Boolean, Boolean),
            Next(MarkerQuestionType.Score, Score));
    }
}
