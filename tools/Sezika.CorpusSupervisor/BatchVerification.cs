using System.Text.Json;

namespace Sezika.CorpusSupervisor;

internal static partial class CheckpointVerifier
{
    internal static int BatchSize(long version) => version switch
    {
        3 or 4 => 1,
        5 => 8,
        _ => throw new InvalidDataException("Unsupported corpus version.")
    };

    // A partial last batch ends its epoch. It never borrows rows from the next one.
    internal static long Updates(long records, long epochs, int batch) =>
        checked(((records + batch - 1) / batch) * epochs);

    internal static long Records(long updates, long records, int batch)
    {
        var perEpoch = Updates(records, 1, batch);
        return checked(updates / perEpoch * records + updates % perEpoch * batch);
    }

    internal readonly record struct Heads(long Choice, long Boolean, long Score)
    {
        internal static Heads Read(JsonElement receipt)
        {
            var heads = receipt.GetProperty("Heads");
            return new(Number(heads, "Choice"), Number(heads, "Boolean"), Number(heads, "Score"));
        }

        internal void Check(long step, Position? previous)
        {
            Require(Choice >= 0 && Choice <= step && Boolean >= 0 && Boolean <= step && Score >= 0 && Score <= step &&
                Choice + Boolean + Score >= step, "Invalid active-head counters.");
            if (previous is not { } start) return;
            var before = start.Active ?? throw new InvalidDataException("Missing v5 predecessor head counters.");
            long count = step - start.Updates;
            long choice = Choice - before.Choice, boolean = Boolean - before.Boolean, score = Score - before.Score;
            Require(count > 0 && choice >= 0 && choice <= count && boolean >= 0 && boolean <= count &&
                score >= 0 && score <= count && choice + boolean + score >= count,
                "AdamW counters cannot follow the previous checkpoint.");
        }
    }

    private static void CheckAccounting(JsonElement report, long completed, long rows, long maximumTokens,
        CancellationToken token)
    {
        long physical = 0, expanded = 0, tokens = 0;
        int sources = 0;
        foreach (var item in report.GetProperty("StageBySource").EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            Require(++sources <= 17 && !string.IsNullOrWhiteSpace(item.Name) && item.Name != "samatv256/jev-decisions-v1",
                "Unexpected training source.");
            var counts = item.Value;
            long n = Number(counts, "Rows"), e = Number(counts, "Examples"), t = Number(counts, "Tokens");
            Require(n > 0 && n <= rows - physical && e == n * (item.Name == "stanfordnlp/snli" ? 6 : 1) &&
                t >= 2 * e && t <= checked(maximumTokens * e), "Unexpected source expansion or token count.");
            physical += n;
            expanded += e;
            tokens = checked(tokens + t);
        }
        Require(Number(report, "CompletedRecords") == completed && physical == rows &&
            Number(report, "StageExamples") == expanded && Number(report, "StageTokens") == tokens,
            "Stage record, example or token totals differ.");
    }

    internal static void CheckBatch(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Require(Updates(9, 2, BatchSize(5)) == 4 && Records(1, 9, 8) == 8 && Records(2, 9, 8) == 9 &&
            Records(3, 9, 8) == 17 && Records(4, 9, 8) == 18 && Records(4, 9, BatchSize(4)) == 4,
            "Physical epoch boundary differs.");
        var previous = new Position(2, new Heads(1, 2, 1));
        new Heads(2, 2, 1).Check(3, previous);
        using var sample = JsonDocument.Parse("""
            {"CompletedRecords":24,"StageExamples":13,"StageTokens":100,
             "StageBySource":{"stanfordnlp/snli":{"Rows":1,"Examples":6,"Tokens":60},"other":{"Rows":7,"Examples":7,"Tokens":40}}}
            """);
        CheckAccounting(sample.RootElement, 24, 8, 8192, token);
        static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Invalid v5 receipt accepted.");
        }
        Reject(() => new Heads(2, 1, 2).Check(3, previous));
        Reject(() => new Heads(3, 2, 1).Check(3, previous));
        Reject(() => new Heads(1, 2, 1).Check(3, previous));
        Reject(() => CheckAccounting(sample.RootElement, 3, 8, 8192, token));
        Reject(() => CheckAccounting(sample.RootElement, 24, 13, 8192, token));
        Reject(() => CheckAccounting(sample.RootElement, 24, 8, 9, token));
    }
}
