using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed record Quality(long Step, int Hits, int PositiveHits, int NegativeHits, int RotationChanges,
    double CrossEntropy, int SnliHits, int FixedPosition, int StableWrong, int ContradictionVotes,
    int MassiveHits, double MassiveCrossEntropy);

// Read only the private v5 run's pinned evaluation. A verified training stage can
// precede its evaluation by several minutes. Never infer a metric from that stage.
internal static class Development
{
    private const string Baseline = "bafc682005c1f58402554f296f8ad5ee532d543a56a8c215c3a8cc668c762415";
    private const string Plan = "5825ac4360207ff5eb7a21211e6dfeee5b19942b55acede72a63721d72719913";
    private const string Sample = "a1c1391499db234deeb8582e345d3c2529eb244d0be28f91c30de5e3797e0447";
    private const string SnliSample = "318700fe41b223ab377a8670588cdc597e3dbdaef046cd17dda777743a9f0253";
    private const string Series = "/root/sezika-experiments/general-v5-20261218-01a28829/full/";
    private const long Total = 1_824_090;
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException();
    }

    private static JsonDocument Read(string path, string digest, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Require((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0);
        using var stream = File.OpenRead(path);
        Require(stream.Length is > 0 and <= 131072);
        var data = new byte[checked((int)stream.Length)];
        stream.ReadExactly(data);
        Require(stream.Length == data.Length && Convert.ToHexStringLower(SHA256.HashData(data)) == digest);
        token.ThrowIfCancellationRequested();
        return JsonDocument.Parse(data, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
    }

    private static int Count(JsonElement row, string key, int max)
    {
        int value = row.GetProperty(key).GetInt32();
        Require(value >= 0 && value <= max);
        return value;
    }

    private static double Loss(JsonElement row, string key)
    {
        double value = row.GetProperty(key).GetDouble();
        Require(double.IsFinite(value) && value >= 0);
        return value;
    }

    private static Quality Project(JsonElement report, JsonElement baseline, long step, CancellationToken token)
    {
        Require(report.GetProperty("RunId").GetString() == "general-17-v5-20261218-01a28829" &&
            report.GetProperty("Status").GetString() == "PASS_state_disjoint_development_GPU_forward_only" &&
            report.GetProperty("Inputs").GetProperty("PlanSha256").GetString() == Plan &&
            report.GetProperty("SampleSha256").GetString() == Sample && report.GetProperty("Updates").GetInt64() == step &&
            !report.GetProperty("QualityAccepted").GetBoolean() && !report.GetProperty("Calibrated").GetBoolean() &&
            report.GetProperty("AdaptationUpdates").GetInt32() == 0 && report.GetProperty("SampleRows").GetInt32() == 544 &&
            report.GetProperty("OriginalForwards").GetInt32() == 544 && report.GetProperty("RotatedForwards").GetInt32() == 321 &&
            report.GetProperty("ValidationPerSource").GetInt32() == 32 && report.GetProperty("DevelopmentRecords").GetInt32() == 1_619_168 &&
            report.GetProperty("OverlapRowsRemoved").GetInt32() == 6725 && report.GetProperty("EligibleDevelopmentRecords").GetInt32() == 1_612_443);
        foreach (string field in new[] { "Inputs", "TrainerSha256", "EvaluatorSha256", "GpuUuid", "UnicodeAuditSha256",
            "StateOverlapFileSha256", "ExcludedStates", "SourceMacroUniformCrossEntropy" })
        {
            token.ThrowIfCancellationRequested();
            Require(JsonElement.DeepEquals(report.GetProperty(field), baseline.GetProperty(field)));
        }

        var sources = report.GetProperty("Sources");
        var expected = baseline.GetProperty("Sources");
        Require(sources.GetArrayLength() == 17 && expected.GetArrayLength() == 17);
        int hits = 0, positive = 0, negative = 0, tp = 0, tn = 0, rotated = 0, changes = 0, massive = -1;
        double loss = 0, massiveLoss = 0;
        for (int i = 0; i < 17; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = sources[i];
            // The fixed sample induces the same source order and supervision in every evaluation.
            foreach (string key in new[] { "Source", "BooleanPositiveTargets", "BooleanNegativeTargets", "Rotations" })
                Require(JsonElement.DeepEquals(source.GetProperty(key), expected[i].GetProperty(key)));
            Require(source.GetProperty("Rows").GetInt32() == 32 && source.GetProperty("UniqueTargets").GetInt32() == 32);
            int pos = Count(source, "BooleanPositiveTargets", 32);
            int neg = Count(source, "BooleanNegativeTargets", 32 - pos);
            int n = Count(source, "Rotations", 32 - pos - neg);
            int correct = Count(source, "TopMatches", 32 - Count(source, "PredictionTies", 32));
            int posHits = Count(source, "BooleanPositiveMatches", pos);
            int negHits = Count(source, "BooleanNegativeMatches", neg);
            Require(posHits + negHits <= correct && correct - posHits - negHits <= 32 - pos - neg);
            hits += correct;
            positive += pos;
            negative += neg;
            tp += posHits;
            tn += negHits;
            rotated += n;
            // The UI uses a fixed denominator for the rotation metric.
            Require(Count(source, "ComparableRotations", n) == n);
            changes += Count(source, "ChangedCandidate", n);
            double ce = Loss(source, "CrossEntropy");
            loss += ce;
            if (source.GetProperty("Source").GetString() == "AmazonScience/massive")
            {
                massive = correct;
                massiveLoss = ce;
            }
        }
        double macro = Loss(report, "SourceMacroCrossEntropy");
        Require(positive == 41 && negative == 102 && rotated == 321 && massive >= 0 &&
            Math.Abs(loss / 17 - macro) < 1e-10);
        var snli = report.GetProperty("Snli");
        var positions = snli.GetProperty("Positions");
        var overall = snli.GetProperty("Overall");
        Require(positions.GetProperty("SampleSha256").GetString() == SnliSample);
        foreach (var part in new[] { positions, overall })
            Require(part.GetProperty("Rows").GetInt32() == 32 && part.GetProperty("Families").GetInt32() == 32 &&
                part.GetProperty("Forwards").GetInt32() == 192);
        int fixedPosition = Count(positions, "OnePosition", 32);
        int stable = Count(overall, "StableCorrect", 32), wrong = Count(overall, "StableWrong", 32);
        Require(stable == Count(positions, "OneIdentityCorrect", 32) && stable + wrong == Count(positions, "OneIdentity", 32) &&
            stable + wrong + Count(overall, "Unstable", 32) == 32 && fixedPosition + stable + wrong <= 32);
        var votes = snli.GetProperty("Votes");
        Require(votes.GetArrayLength() == 3);
        int snliHits = 0, contradictions = 0, ties = 0;
        ReadOnlySpan<int> byTruth = [54, 60, 78];
        for (int i = 0; i < 3; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = votes[i];
            Require(row.GetArrayLength() == 4);
            int sum = 0;
            for (int j = 0; j < 4; j++)
            {
                int value = row[j].GetInt32();
                Require(value >= 0 && value <= byTruth[i]);
                sum += value;
                if (i == j) snliHits += value;
                if (j == 2) contradictions += value;
                if (j == 3) ties += value;
            }
            Require(sum == byTruth[i]);
        }
        Require(snliHits == Count(overall, "Hits", 192) && ties == Count(overall, "Ties", 192) &&
            snliHits >= 6 * stable && 192 - snliHits - ties >= 6 * wrong);
        return new(step, hits, tp, tn, changes, macro, snliHits, fixedPosition, wrong, contradictions, massive, massiveLoss);
    }

    internal static Quality? Latest(string root, string log, string ledger, CancellationToken token)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        timer.CancelAfter(TimeSpan.FromSeconds(2));
        var ct = timer.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            Require(log.Length <= 1024 * 1024 && ledger.Length <= 1024 * 1024);
            // Both writers append lines. Ignore an incomplete final write.
            int end = log.LastIndexOf('\n') + 1;
            int start = end == 0 ? 0 : log.LastIndexOf("\ndevelopment=", end - 1, end, StringComparison.Ordinal) + 1;
            bool hasReceipt = start > 0 || log.StartsWith("development=", StringComparison.Ordinal) && end > 0;
            int complete = ledger.LastIndexOf('\n') + 1;
            if (complete > 0 && !hasReceipt) return null; // Last evaluation outside the monitored tail.
            Require((File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0);
            using var seed = Read(Path.Combine(root, "clean-v5.json"), Baseline, ct);
            if (complete == 0)
                return hasReceipt ? null : Project(seed.RootElement, seed.RootElement, 64, ct);

            int newline = log.IndexOf('\n', start);
            Require(newline > start && newline - start <= 256);
            var receipt = log[start..newline].TrimEnd('\r').Split(' ');
            Require(receipt.Length == 3 && receipt[1].StartsWith("source_macro_ce=", StringComparison.Ordinal) &&
                receipt[2].StartsWith("sha=", StringComparison.Ordinal) && receipt[2].Length == 68);
            long step = long.Parse(receipt[0].AsSpan("development=".Length), NumberStyles.None, Culture);
            double ce = double.Parse(receipt[1].AsSpan("source_macro_ce=".Length), NumberStyles.Float, Culture);
            string[] entries = ledger[..complete].Split('\n', 1026);
            Require(entries.Length is >= 2 and <= 1025);
            long previous = 64;
            int match = 0;
            string? cursor = null;
            for (int i = 1; i < entries.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                string line = entries[i - 1].TrimEnd('\r');
                Require(line.Length is > 0 and <= 512);
                var fields = line.Split('\t');
                Require(fields.Length == 5 && fields[2] == Series + FormattableString.Invariant($"stage-{i:D4}") &&
                    fields[3].Length == 64 && fields[3].All(char.IsAsciiHexDigit) &&
                    fields[4].Length == 64 && fields[4].All(char.IsAsciiHexDigit));
                long done = long.Parse(fields[1], NumberStyles.None, Culture);
                Require(done > previous && done <= (previous < 4096 ? 4096 : Math.Min(Total, previous + 16_384)));
                previous = done;
                if (step == done) { match = i; cursor = fields[4]; }
            }
            // A new ledger entry can arrive before its evaluation is complete.
            Require(match > 0 && match >= entries.Length - 2);
            string full = Path.Combine(root, "full");
            string stage = Path.Combine(full, FormattableString.Invariant($"stage-{match:D4}"));
            Require((File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0 &&
                (File.GetAttributes(stage) & FileAttributes.ReparsePoint) == 0);
            using var evaluation = Read(Path.Combine(stage, "development.json"), receipt[2][4..], ct);
            Require(evaluation.RootElement.GetProperty("CursorSha256").GetString() == cursor);
            var quality = Project(evaluation.RootElement, seed.RootElement, step, ct);
            Require(quality.CrossEntropy == ce);
            return quality;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or
            JsonException or KeyNotFoundException or FormatException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    internal static void Check(string root, string log, string ledger, CancellationToken token)
    {
        Require(Latest(root, "", "", token) is { Step: 64, Hits: 137, SnliHits: 65, FixedPosition: 29 });
        Console.WriteLine("PASS pinned 64-step development baseline.");
        var actual = Latest(root, log, ledger, token);
        Require(actual is { Step: 4096, Hits: 258, PositiveHits: 17, NegativeHits: 78, RotationChanges: 105,
            SnliHits: 73, FixedPosition: 1, StableWrong: 8, ContradictionVotes: 157, MassiveHits: 5,
            CrossEntropy: > 1.53112 and < 1.53113, MassiveCrossEntropy: > 4.32133 and < 4.32134 });
        string next = ledger.Replace("stage-0001", "stage-0002", StringComparison.Ordinal)
            .Replace("\t4096\t", "\t20480\t", StringComparison.Ordinal);
        Require(Latest(root, log + "development=20480 source_macro_ce=1", ledger + next, token) == actual);
        Require(Latest(root, "", ledger, token) is null);
        Require(Latest(root, log, "", token) is null);
        Require(Latest(root, log.Replace("sha=bf140a06", "sha=0f140a06", StringComparison.Ordinal), ledger, token) is null);
        Require(Latest(root, log.Replace("source_macro_ce=1.", "source_macro_ce=2.", StringComparison.Ordinal), ledger, token) is null);
        Require(Latest(root, log, ledger.Replace("d5861354", "15861354", StringComparison.Ordinal), token) is null);
        Require(Latest(root, log, ledger.Replace("stage-0001", "stage-0002", StringComparison.Ordinal), token) is null);
        Console.WriteLine("PASS 4096-step metrics, pending evaluation, truncated log and mismatched receipts.");
    }
}
