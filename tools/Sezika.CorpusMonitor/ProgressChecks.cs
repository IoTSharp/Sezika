using System.Globalization;
using System.Text;

internal static class ProgressChecks
{
    // Parser-only fixtures. Nothing is written to a run directory or published.
    internal static void CheckTransition(SeriesBinding binding, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        binding.Validate();
        long seed = binding.SeedStep;
        long target = SeriesBinding.Target(seed);
        var now = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
        string Receipt(string path) => FormattableString.Invariant(
            $"2026-12-18T23:59:59Z\t{target}\t{path}\t{binding.PlanSha}\t{binding.BaselineSha}\n");
        static string Line(long step, long end) => FormattableString.Invariant(
            $"train-corpus updates={step}/1824090,phase_end={end},epoch={(step == SeriesBinding.Total ? 1 : 0)},records={step * 8},tokens=64,loss=0.25,elapsed=3s\n");
        Snapshot Parse(string text, string ledger = "") => Progress.Parse(text, ledger, now, now, token, binding);
        var launch = FormattableString.Invariant(
            $"parent=1 child=2 argv=train-corpus --resume /seed/checkpoint-{seed:D10} --stage-updates {target - seed} --output {binding.Stage(1)} --timeout-seconds 21600\n");
        string ledger = Receipt(binding.Stage(1));
        var starting = Parse(launch);
        var first = Parse(Line(seed + 1, target));
        var verified = Parse(Line(target, target), ledger);
        if (starting.State != "starting" || starting.Verified != seed || first.Updates != seed + 1 ||
            first.Saved != seed || first.Verified != seed || first.StageStart != seed || first.StageEnd != target ||
            verified.Verified != target || verified.Stage != 1 || verified.StageStart != seed ||
            Parse(Line(seed, target)).State != "unavailable" ||
            Parse(Line(target, target), Receipt("/wrong" + binding.Stage(1))).State != "unavailable" ||
            Parse(Line(target, target), Receipt(binding.Stage(2))).State != "unavailable")
            throw new InvalidDataException("Continuation progress identity differs.");
        if (target < SeriesBinding.Total)
        {
            var next = Parse(Line(target + 1, SeriesBinding.Target(target)), ledger);
            if (next.Stage != 2 || next.StageStart != target || next.Verified != target || next.Updates != target + 1)
                throw new InvalidDataException("Second continuation stage differs.");
        }
        Console.WriteLine($"PASS parser-only transition seed={seed} end={target}");
    }

    internal static void Run(CancellationToken token)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        timer.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = timer.Token;
        var now = new DateTimeOffset(2026, 12, 18, 9, 50, 19, TimeSpan.Zero);
        const string health = "health_utc=2026-12-18T09:50:18.0796040Z ok=True ms=91 free_gib=81\n";
        const string seed = "train-corpus updates=65/1824090,phase_end=4096,epoch=0,records=520,tokens=1312,loss=0.1345530520366454,elapsed=22.2s\n";
        const string finish = "train-corpus updates=4096/1824090,phase_end=4096,epoch=0,records=32768,tokens=1677,loss=0.007101741973150305,elapsed=3851.6s\n";
        const string save = "complete checkpoint=4096,save_seconds=41.41,remaining_seconds=17707.0\n";
        const string ledger = "2026-12-18T09:43:01.4811620Z\t4096\t/root/sezika-experiments/general-v5-20261218-01a28829/full/stage-0001\t514aed56f6177694de2c513d795b06d4d9da577fba57d4faa54ed56871049b95\td5861354cebe3136ca88c30096d2b8fd0193f96993304bb725ddc6e8a5d35255\n";
        const string start = "train-corpus updates=4097/1824090,phase_end=20480,epoch=0,records=32776,tokens=1707,loss=0.003980626204124163,elapsed=24.7s\n";
        const string latest = "train-corpus updates=4420/1824090,phase_end=20480,epoch=0,records=35360,tokens=1702,loss=0.34589792214440274,elapsed=333.6s\n";
        int count = 0;
        Snapshot Parse(string log, string receipts = "") => Progress.Parse(log, receipts, now, now, ct);
        void Check(bool valid)
        {
            ct.ThrowIfCancellationRequested();
            if (!valid) throw new InvalidDataException($"Progress check {count + 1} failed.");
            count++;
        }

        Check(Parse(seed) is { State: "running", Updates: 65, Saved: 64, Verified: 64, Stage: 1, Rate: null });
        Console.WriteLine("PASS single v5 progress observation.");
        Check(Parse("") is { State: "unavailable", Recent.Length: 0 });
        Check(Parse(seed + finish) is { State: "saving", Updates: 4096, Saved: 64 });
        Check(Parse(finish + save + "checkpoint=3072 verifying=moments.safetensors bytes=1/2\nverified=4096/1824090 records=32768/14592720\n")
            is { State: "verifying", Updates: 4096, Saved: 4096, Verified: 64 });
        Check(Parse(finish + save + "clean development GPU forward=544/544\n", ledger)
            is { State: "evaluating", Verified: 4096, Rate: null, Stage: 1, StageStart: 64 });
        var resumed = Parse(seed + finish + save + start + health + latest, ledger);
        Check(resumed is { State: "running", Stage: 2, StageStart: 4096, StageEnd: 20480, Updates: 4420,
            Saved: 4096, Verified: 4096, HealthMs: 91, FreeGiB: 81, Recent.Length: 2, Rate: > 1.04 and < 1.05 });
        Check(Parse(health + latest + "train-corpus updates=4430", ledger) is
            { State: "running", Stage: 2, StageStart: 4096, Updates: 4420, Recent.Length: 1, Rate: null });
        Check(Parse(start + "health_failure=HttpRequestException\n", ledger).HealthMs == null);
        string stalled = start + latest + health.Replace("09:50:18", "09:47:10", StringComparison.Ordinal) + health;
        Check(Parse(stalled, ledger) is { State: "stalled", Rate: null, Updates: 4420 });
        Check(Parse(stalled + latest.Replace("4420/", "4430/", StringComparison.Ordinal)
            .Replace("35360", "35440", StringComparison.Ordinal).Replace("333.6", "503.6", StringComparison.Ordinal), ledger)
            is { State: "running", Updates: 4430 });
        Check(Parse(latest + "System.InvalidDataException: invalid input\n", ledger).State == "failed");
        Check(Parse(finish + save + "saved=4096/1824090 stopped=True cancelled=False validation=NOT_RUN\n", ledger).State == "stopped");
        Check(Parse(finish + "validated=1824090 quality_accepted=false calibrated=false\n", ledger).State == "unavailable");
        Check(Progress.Parse(seed, "", now.AddMinutes(-2), now, ct) is { State: "stale", Rate: null });
        Check(Progress.Parse(seed, "", now.AddMinutes(2), now, ct).State == "stale");
        Check(Progress.Parse(health + latest, ledger, now.AddMinutes(2), now.AddMinutes(2), ct).State == "stale");
        Check(Parse(seed.Replace("1824090", "14592720", StringComparison.Ordinal)).State == "unavailable");
        Check(Parse(seed.Replace("520,", "65,", StringComparison.Ordinal)).State == "unavailable");
        Check(Parse(seed.Replace("loss=0.", "loss=NaN", StringComparison.Ordinal)).State == "unavailable");
        Check(Parse(start + latest + start, ledger).State == "unavailable");
        Check(Parse(latest, ledger + ledger).State == "unavailable");
        Check(Parse(latest, ledger.Replace("stage-0001", "stage-0002", StringComparison.Ordinal)).State == "unavailable");
        Check(Parse(latest, ledger.Replace("514aed56", "zzzzzzzz", StringComparison.Ordinal)).State == "unavailable");
        var partial = ledger.Replace("\t4096\t", "\t3000\t", StringComparison.Ordinal);
        const string next = "train-corpus updates=3001/1824090,phase_end=4096,epoch=0,records=24008,tokens=1160,loss=0.04,elapsed=20.2s\n";
        Check(Parse(seed + next, partial) is { Stage: 2, StageStart: 3000, StageEnd: 4096, Updates: 3001,
            Verified: 3000, Recent.Length: 1, Rate: null });
        Check(Parse(health + "health_failure=HttpRequestException\n" + latest, ledger).HealthMs == null);

        // A tail can start in the middle of a long stage, beyond its launch and
        // with no sample retained from the preceding training process.
        var tail = new StringBuilder("complete checkpoint=16384,save_seconds=24.0,remaining_seconds=4000.0\n");
        for (int i = 0; i < 121; i++)
        {
            ct.ThrowIfCancellationRequested();
            long step = 16_390 + 10 * i;
            tail.Append(CultureInfo.InvariantCulture,
                $"train-corpus updates={step}/1824090,phase_end=20480,epoch=0,records={step * 8},tokens=1104,loss=0.125,elapsed={12000 + 10 * i}s\n");
        }
        var truncated = Parse(tail.ToString(), ledger);
        Check(truncated is { State: "running", Stage: 2, StageStart: 4096, Saved: 16384, Recent.Length: 120,
            Updates: 17590, Rate: 1 } && truncated.Recent[0].Update == 16400);
        Console.WriteLine("PASS trimmed tail and stage transition checks.");

        var receipts = new StringBuilder(ledger);
        long done = 4096;
        for (int stage = 2; stage <= 113 && done < 1_824_090; stage++)
        {
            ct.ThrowIfCancellationRequested();
            done = Math.Min(done + 16_384, 1_824_090);
            receipts.Append(ledger.Replace("\t4096\t", FormattableString.Invariant($"\t{done}\t"), StringComparison.Ordinal)
                .Replace("stage-0001", FormattableString.Invariant($"stage-{stage:D4}"), StringComparison.Ordinal));
        }
        const string final = "train-corpus updates=1824090/1824090,phase_end=1824090,epoch=1,records=14592720,tokens=1234,loss=0.01,elapsed=6000.1s\n";
        Check(Parse(final, receipts.ToString()) is { State: "verifying", Verified: 1_824_090, Rate: null });
        Check(Parse(final + "validated=1824090 quality_accepted=false calibrated=false\n", receipts.ToString()) is
            { State: "completed", Stage: 113, Updates: 1_824_090, Verified: 1_824_090, Rate: null });
        Console.WriteLine($"PASS {count} bounded parser checks only.");

        var migrated = SeriesBinding.Original with { SeedStep = 52_513, Series = "/root/trial/full" };
        CheckTransition(migrated, ct);
        CheckTransition(migrated with { SeedStep = 1_824_089, Series = "/root/trial/rollback-2",
            LogFile = "rollback-2.log", BaselineFile = "rollback-2.json" }, ct);
        void RejectBinding(SeriesBinding value)
        {
            ct.ThrowIfCancellationRequested();
            try { value.Validate(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Unexpected continuation identity accepted.");
        }
        RejectBinding(migrated with { SeedStep = 0 });
        RejectBinding(migrated with { SeedStep = SeriesBinding.Total });
        RejectBinding(migrated with { Series = "/root/trial/../full" });
        RejectBinding(migrated with { LogFile = "../old.log" });
        RejectBinding(migrated with { BaselineFile = "/root/old.json" });
        RejectBinding(migrated with { PlanSha = "0" });
        RejectBinding(migrated with { BaselineSha = new string('X', 64) });
        Console.WriteLine("PASS continuation bounds and file names.");
    }
}
