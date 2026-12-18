using System.Globalization;

internal sealed record Sample(long Update, double Loss, int Tokens, double Seconds);
internal sealed record Snapshot(string State, DateTimeOffset UpdatedUtc, long Updates, long Saved, long Verified,
    long StageStart, long StageEnd, int Stage, double? Rate, int? HealthMs, long? FreeGiB, Sample[] Recent);

// The running series has a verified 64-step seed outside full/verified.tsv. Only the
// ledger can advance Verified. Neither the hash progress nor the retirement of old
// checkpoints constitutes a new save. No paths, argv or input text leave this reader.
internal static class Progress
{
    private const long Total = 1_824_090, Seed = 64;
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private static long Target(long start) => start < 4096 ? 4096 : Math.Min(Total, start + 16_384);

    internal static Snapshot Parse(string log, string ledger, DateTimeOffset logUtc, DateTimeOffset now,
        CancellationToken token)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        timer.CancelAfter(TimeSpan.FromSeconds(2));
        var ct = timer.Token;
        ct.ThrowIfCancellationRequested();
        logUtc = logUtc.ToUniversalTime();
        try
        {
            Require(log.Length <= 2 * 1024 * 1024 && ledger.Length <= 1024 * 1024);
            long prior = Seed, verified = Seed;
            int accepted = 0;
            DateTimeOffset lastReceipt = default;
            foreach (string line in Lines(ledger, 1024, ct))
            {
                var row = line.Split('\t');
                Require(row.Length == 5 && row[2].EndsWith($"/full/stage-{accepted + 1:D4}", StringComparison.Ordinal)
                    && Digest(row[3]) && Digest(row[4]));
                var utc = Utc(row[0]);
                long step = Integer(row[1]);
                Require(utc >= lastReceipt && utc <= now.AddSeconds(5) && step > verified && step <= Target(verified));
                prior = verified;
                verified = step;
                lastReceipt = utc;
                accepted++;
            }

            long updates = verified, saved = verified, start = prior;
            int stage = Math.Max(1, accepted);
            long end = accepted == 0 ? Target(Seed) : verified;
            string state = accepted == 0 ? "unavailable" : "verifying";
            int? health = null;
            long? free = null;
            DateTimeOffset? heartbeat = null;
            DateTimeOffset? firstHealthAfterUpdate = null;
            var recent = new Queue<Sample>(120);
            Sample? last = null;
            void Begin()
            {
                Require(verified < Total && accepted < 1024);
                if (stage == accepted + 1) return;
                stage = accepted + 1;
                start = verified;
                end = Target(start);
                recent.Clear();
                last = null;
            }

            foreach (string line in Lines(log, 32_768, ct))
            {
                if (line.StartsWith("health_utc=", StringComparison.Ordinal))
                {
                    var fields = line.Split(' ');
                    Require(fields.Length == 4 && fields[1] is "ok=True" or "ok=False");
                    heartbeat = Utc(Value(fields[0], "health_utc="));
                    if (state == "running") firstHealthAfterUpdate ??= heartbeat;
                    var ms = Integer(Value(fields[2], "ms="));
                    Require(ms <= int.MaxValue);
                    health = fields[1] == "ok=True" ? (int)ms : null;
                    free = Integer(Value(fields[3], "free_gib="));
                }
                else if (line.StartsWith("health_failure=", StringComparison.Ordinal)) health = null;
                else if (line.StartsWith("parent=", StringComparison.Ordinal))
                {
                    if (line.Contains(" argv=train-corpus ", StringComparison.Ordinal) &&
                        line.Contains($"/checkpoint-{verified:D10} --stage-updates {Target(verified) - verified} ", StringComparison.Ordinal) &&
                        line.Contains($"/full/stage-{accepted + 1:D4} --timeout-seconds ", StringComparison.Ordinal))
                    {
                        Begin();
                        state = "starting";
                    }
                    else if (line.Contains(" argv=evaluate ", StringComparison.Ordinal) &&
                        line.Contains($"/full/stage-{accepted:D4}/checkpoint-{verified:D10} ", StringComparison.Ordinal))
                        state = "evaluating";
                    else if (line.Contains(" argv=validate-corpus ", StringComparison.Ordinal) && verified == Total)
                        state = "verifying";
                }
                else if (line.StartsWith("train-corpus updates=", StringComparison.Ordinal))
                {
                    var (sample, bound) = Training(line);
                    if (sample.Update <= prior) continue;
                    // A large log may have lost its process-start line. Use the ledger
                    // boundary, never the first observed sample, to recover the stage.
                    if (sample.Update > verified) Begin();
                    Require(sample.Update > start && bound == Target(start) && sample.Update <= end);
                    if (last != null) Require(sample.Update > last.Update && sample.Seconds > last.Seconds);
                    if (recent.Count == 120) recent.Dequeue();
                    recent.Enqueue(sample);
                    last = sample;
                    if (sample.Update > verified)
                    {
                        Require(sample.Update >= updates);
                        updates = sample.Update;
                        firstHealthAfterUpdate = null;
                        state = updates == end ? "saving" : "running";
                    }
                }
                else if (line.StartsWith("complete checkpoint=", StringComparison.Ordinal))
                {
                    var fields = line.Split(',');
                    Require(fields.Length == 3 && Real(Value(fields[1], "save_seconds=")) >= 0 &&
                        Real(Value(fields[2], "remaining_seconds=")) >= 0);
                    long step = Integer(Value(fields[0], "complete checkpoint="));
                    if (step <= verified) continue;
                    Begin();
                    Require(step >= updates && step <= end);
                    saved = updates = step;
                    firstHealthAfterUpdate = null;
                    state = step == end ? "verifying" : "running";
                }
                else if (line.StartsWith("training timing records=", StringComparison.Ordinal))
                    state = "verifying";
                else if (line.StartsWith("verified=", StringComparison.Ordinal))
                {
                    // The sequencer prints this after flushing the ledger. When reads
                    // race, a log line alone is insufficient to certify a checkpoint.
                    if (line.StartsWith($"verified={verified}/{Total} ", StringComparison.Ordinal)) state = "verifying";
                }
                else if (line.StartsWith("clean development GPU forward=", StringComparison.Ordinal) ||
                    line.StartsWith("SNLI six orders=", StringComparison.Ordinal) ||
                    line.StartsWith($"development={verified} ", StringComparison.Ordinal))
                    state = "evaluating";
                else if (line == $"validated={Total} quality_accepted=false calibrated=false")
                {
                    Require(verified == Total);
                    state = "completed";
                }
                else if (line.StartsWith("saved=", StringComparison.Ordinal) && line.EndsWith(" validation=NOT_RUN", StringComparison.Ordinal))
                    state = "stopped";
                else if (line.StartsWith("Unhandled exception", StringComparison.Ordinal) ||
                    (line.StartsWith("System.", StringComparison.Ordinal) && line.Contains("Exception:", StringComparison.Ordinal)))
                    state = "failed";
            }

            bool Fresh(DateTimeOffset time) => time <= now.AddSeconds(5) && time >= now.AddSeconds(-90);
            if (state is not ("stopped" or "completed" or "failed" or "unavailable") &&
                (!Fresh(logUtc) || (heartbeat.HasValue && !Fresh(heartbeat.Value))))
                state = "stale";
            // The supervisor continues its health probes even when the trainer blocks.
            if (state == "running" && firstHealthAfterUpdate is { } firstHealth &&
                now - firstHealth >= TimeSpan.FromMinutes(2))
                state = "stalled";
            double? rate = null;
            if (state == "running" && recent.Count > 1 && last != null)
            {
                double latest = last.Seconds;
                var first = recent.First(point => latest - point.Seconds <= 1800);
                if (last.Seconds - first.Seconds >= 30)
                    rate = (last.Update - first.Update) / (last.Seconds - first.Seconds);
            }
            ct.ThrowIfCancellationRequested();
            return new(state, logUtc, updates, saved, verified, start, end, stage, rate, health, free, recent.ToArray());
        }
        catch (InvalidDataException)
        {
            return new("unavailable", logUtc, 0, 0, 0, 0, 0, 0, null, null, null, []);
        }
    }

    private static (Sample Sample, long End) Training(string line)
    {
        var fields = line.Split(',');
        Require(fields.Length == 7);
        var progress = Value(fields[0], "train-corpus updates=").Split('/');
        Require(progress.Length == 2 && Integer(progress[1]) == Total);
        long update = Integer(progress[0]), end = Integer(Value(fields[1], "phase_end="));
        Require(update > Seed && update <= end && end <= Total &&
            Integer(Value(fields[2], "epoch=")) == (update == Total ? 1 : 0) &&
            Integer(Value(fields[3], "records=")) == update * 8);
        long tokens = Integer(Value(fields[4], "tokens="));
        double loss = Real(Value(fields[5], "loss="));
        string elapsed = Value(fields[6], "elapsed=");
        Require(tokens is > 0 and <= 8 * 6 * 8192 && loss >= 0 && elapsed.EndsWith('s'));
        double seconds = Real(elapsed[..^1]);
        Require(seconds is > 0 and <= 21600);
        return (new(update, loss, (int)tokens, seconds), end);
    }

    private static IEnumerable<string> Lines(string text, int maximum, CancellationToken token)
    {
        int offset = 0;
        for (int count = 0; count <= maximum && offset < text.Length; count++)
        {
            token.ThrowIfCancellationRequested();
            int end = text.IndexOf('\n', offset);
            if (end < 0) yield break; // Ignore a writer's incomplete final line.
            Require(count < maximum && end - offset <= 4096);
            yield return text[offset..end].TrimEnd('\r');
            offset = end + 1;
        }
    }

    private static bool Digest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    private static DateTimeOffset Utc(string value) =>
        value.EndsWith('Z') && DateTimeOffset.TryParse(value, Culture, DateTimeStyles.AdjustToUniversal, out var utc)
            ? utc : throw new InvalidDataException();
    private static long Integer(string text) => long.TryParse(text, NumberStyles.None, Culture, out var value)
        ? value : throw new InvalidDataException();
    private static double Real(string text) =>
        double.TryParse(text, NumberStyles.Float, Culture, out var value) && double.IsFinite(value)
            ? value : throw new InvalidDataException();
    private static string Value(string field, string prefix) => field.StartsWith(prefix, StringComparison.Ordinal)
        ? field[prefix.Length..] : throw new InvalidDataException();
    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException();
    }
}
