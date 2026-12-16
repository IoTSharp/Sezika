using System.Text;
using System.Text.Json;

namespace Sezika.RepositoryTrainer;

internal static partial class CorpusWorkflow
{
    private static (Corpus Corpus, CorpusSourcePolicy Policy, HashSet<string> Overlap) OpenBiasSource(
        string planPath, string trainer, string audit, RunBudget budget)
    {
        // The pinned Unicode scan used the v3 plan with the same corpus, tokenizer and encoding.
        // Its 3,135-key ledger excludes dev states overlapping *any* original train source.
        string sidecar = audit + ".state-overlap.sha256";
        if (Data.FileHash(planPath, budget) != BiasRows.Plan || Data.FileHash(audit, budget) != BiasRows.Audit ||
            Data.FileHash(sidecar, budget) != BiasRows.Overlap)
            throw new InvalidDataException("Frozen v4 plan, full Unicode audit or overlap ledger differs.");
        var plan = Assets.Read(planPath, CorpusWorkflowJson.Default.CorpusRunPlan);
        if (plan.SchemaVersion != 4 || plan.SequenceEncoding != "json-unicode-v1" ||
            plan.DatasetCommit != BiasRows.Dataset || !plan.ExperimentalOnly || plan.MaximumTokens != 8192 ||
            Data.FileHash(trainer, budget) != plan.TrainerSha256)
            throw new InvalidDataException("Wrong v4 parent, encoding or trainer.");
        var corpus = new Corpus(plan.CorpusRoot, plan.CorpusManifestSha256, plan.CorpusBindingsSha256, budget);
        var policy = TrainingPolicy(corpus, Lengths(plan, corpus, budget), budget);
        if (policy.Sha256 != BiasRows.Policy || corpus.Manifest.FormalTrainingAdmitted)
            throw new InvalidDataException("Private policy mismatch.");
        var overlap = new HashSet<string>(StringComparer.Ordinal);
        using (var reader = File.OpenText(sidecar))
        {
            for (int i = 0; i < 3135; i++)
            {
                budget.Check();
                if (reader.ReadLine() is not { Length: 64 } key || !key.All(char.IsAsciiHexDigitLower) || !overlap.Add(key))
                    throw new InvalidDataException("Truncated or invalid state ledger.");
            }
            if (reader.ReadLine() != null) throw new InvalidDataException("Extra states.");
        }
        return (corpus, policy, overlap);
    }

    internal static void BiasInputs(string planPath, string trainer, string audit, string? output, RunBudget budget)
    {
        var (corpus, policy, overlap) = OpenBiasSource(planPath, trainer, audit, budget);
        bool tiny = output is null;
        var rows = new List<TrainingRow>(BiasRows.Maximum);
        var isolation = new BiasRows.Isolation();
        int dev = 0, positives = 0;
        foreach (var group in BiasRows.Groups)
        {
            budget.Check();
            int physical = 0, admitted = 0, rawPositive = 0, dropped = 0, selected = 0, positive = 0;
            double mass = 0;
            bool allBoolQ = group.Source == BiasRows.BoolQ;
            foreach (var item in corpus.Rows(budget, group.Source, group.Split))
            {
                budget.Check();
                if (++physical > 100_000) throw new InvalidDataException("Source prefix limit.");
                if (item.Excluded) continue;
                var row = item.Row;
                if (++admitted > group.Count && allBoolQ || policy.Failure(row) != null)
                    throw new InvalidDataException("Source denominator or provenance differs.");
                if (allBoolQ)
                {
                    if (row.Target is not ([0f, 1f] or [1f, 0f])) throw new InvalidDataException("Unexpected BoolQ labels.");
                    if (row.Target[1] == 1f) rawPositive++;
                }
                if (group.Split == "development" && overlap.Contains(BiasRows.StateKey(row.State)))
                {
                    dropped++;
                    continue;
                }
                isolation.Admit(row, group);
                rows.Add(row);
                selected++;
                if (row.Type == MarkerQuestionType.Boolean)
                {
                    if (row.Target[1] > row.Target[0]) positive++;
                    mass += row.Target[1];
                }
                if (selected % 2048 == 0) Console.WriteLine($"selected {group.Source} {group.Split} {selected}/{group.Count}");
                if (tiny || (!allBoolQ && selected == group.Count)) break;
            }
            if (tiny ? selected != 1 : selected + (allBoolQ ? dropped : 0) != group.Count)
                throw new InvalidDataException($"Incomplete {group.Source} {group.Split} prefix.");
            if (!tiny && allBoolQ && (physical != group.Count || admitted != physical ||
                rawPositive != (group.Split == "train" ? 5330 : 544)))
                throw new InvalidDataException("Full BoolQ class or row count differs.");
            if (allBoolQ && group.Split == "development") (dev, positives) = (selected, positive);
            Console.WriteLine(FormattableString.Invariant($"source={group.Source} split={group.Split} physical={physical} admitted={admitted} overlap={dropped} selected={selected} booleanPositive={positive} trueMass={mass:R}"));
        }
        if (output == null)
        {
            Console.WriteLine($"PASS tiny rows={rows.Count} no output");
            return;
        }
        string path = Path.GetFullPath(output);
        _ = Data.Within(Path.GetDirectoryName(path)!, Path.GetFileName(path));
        var header = BiasRows.Header(dev, positives);
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(file, new UTF8Encoding(false, true)) { NewLine = "\n" })
        {
            writer.WriteLine(JsonSerializer.Serialize(header, BiasJson.Default.BiasHeader));
            for (int i = 0; i < rows.Count && i < BiasRows.Maximum; i++)
            {
                budget.Check();
                writer.WriteLine(JsonSerializer.Serialize(rows[i], TrainerJson.Default.TrainingRow));
                if (file.Position > BiasRows.Limit) throw new InvalidDataException("Oversized input package.");
                if ((i + 1) % 4096 == 0) Console.WriteLine($"wrote {i + 1}/{rows.Count}");
            }
            writer.Flush();
            file.Flush(true);
        }
        string hash = Data.FileHash(path, budget);
        if (BiasRows.Load(path, hash, budget).Length != rows.Count)
            throw new InvalidDataException("Readback count mismatch.");
        Console.WriteLine($"PASS private training={header.Train} boolq_dev={dev} choice_dev={header.ChoiceDevelopment} sha256={hash} bytes={new FileInfo(path).Length}");
    }
}
