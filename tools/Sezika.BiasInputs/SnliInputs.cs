using System.Text;
using System.Text.Json;
using Sezika;

namespace Sezika.RepositoryTrainer;

internal static partial class CorpusWorkflow
{
    private const string FrozenRows = "7cfce4369791065a7da310bc3de4a8866436786878851b83883319303546a8c5";
    private const string SnliSource = "stanfordnlp/snli";

    private sealed class DevelopmentKeys
    {
        private readonly HashSet<string> ids = new(StringComparer.Ordinal);
        private readonly HashSet<string> families = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> states = new(StringComparer.Ordinal);

        internal void Remember(TrainingRow row)
        {
            ids.Add(row.RecordId);
            families.Add(row.Family);
            states.Add(BiasRows.StateKey(row.State));
        }

        internal bool Available(TrainingRow row) => !ids.Contains(row.RecordId) &&
            !families.Contains(row.Family) && !states.Contains(BiasRows.StateKey(row.State));
    }

    private static string SnliLine(TrainingRow row) => JsonSerializer.Serialize(row, TrainerJson.Default.TrainingRow);

    internal static void SnliInputs(string planPath, string trainer, string audit, string frozenPath,
        string output, bool tiny, RunBudget budget)
    {
        var path = Path.GetFullPath(output);
        _ = Data.Within(Path.GetDirectoryName(path)!, Path.GetFileName(path));
        if (Path.Exists(path)) throw new IOException("New SNLI development output required.");
        var (corpus, policy, overlap) = OpenBiasSource(planPath, trainer, audit, budget);
        var frozen = BiasRows.Load(frozenPath, FrozenRows, budget);
        if (frozen.Length != BiasRows.Maximum) throw new InvalidDataException("Incomplete v5 input.");
        var prefix = new List<TrainingRow>(64);
        var keys = new DevelopmentKeys();
        foreach (var row in frozen)
        {
            budget.Check();
            keys.Remember(row);
            if (row.Source!.Dataset == SnliSource && row.Split == "development") prefix.Add(row);
        }
        if (prefix.Count != 64 || prefix.Select(r => r.Family).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 10)
            throw new InvalidDataException("Expected the frozen 64 SNLI rows from 10 families.");

        int count = tiny ? 1 : 64;
        var group = BiasRows.Groups.Single(g => g.Source == SnliSource && g.Split == "development");
        var verified = new BiasRows.Isolation();
        int physical = 0, excluded = 0, blocked = 0, repeated = 0, matched = 0;
        var lines = new List<string>(count);
        // Preserve corpus order and avoid choosing new families by label or prediction.
        foreach (var item in corpus.Rows(budget, group.Source, group.Split))
        {
            budget.Check();
            if (++physical > 100_000) throw new InvalidDataException("SNLI prefix bound.");
            if (physical % 1024 == 0) Console.WriteLine($"SNLI scanned={physical} selected={lines.Count}/{count}");
            if (item.Excluded) { excluded++; continue; }
            var row = item.Row;
            if (policy.Failure(row) != null || row.Type != MarkerQuestionType.Choice ||
                row.Candidates.Length != 3 || row.Target.Count(t => t == 1f) != 1 || row.Target.Any(t => t is not (0f or 1f)))
                throw new InvalidDataException("SNLI provenance, candidate count or hard label differs.");
            if (overlap.Contains(BiasRows.StateKey(row.State))) { blocked++; continue; }
            if (matched < prefix.Count)
            {
                if (SnliLine(prefix[matched]) != SnliLine(row))
                    throw new InvalidDataException($"SNLI prefix mismatch at row {matched + 1}.");
                matched++;
                continue;
            }
            if (!keys.Available(row)) { repeated++; continue; }
            verified.Admit(row, group);
            keys.Remember(row);
            lines.Add(SnliLine(row));
            if (lines.Count == 1 || lines.Count % 16 == 0)
                Console.WriteLine($"SNLI new development families={lines.Count}/{count} physical={physical}");
            if (lines.Count == count) break;
        }
        if (matched != prefix.Count || lines.Count != count || physical != excluded + blocked + repeated + matched + count)
            throw new InvalidDataException("SNLI development prefix or denominator incomplete.");

        // Each line retains the complete TrainingRow provenance. Verify exact bytes after close.
        var bytes = new UTF8Encoding(false, true).GetBytes(string.Join("\n", lines) + "\n");
        if (bytes.Length > 16 * 1024 * 1024) throw new InvalidDataException("SNLI output exceeds 16 MiB.");
        budget.Check();
        using (var outputFile = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            outputFile.Write(bytes);
            outputFile.Flush(true);
        }
        string sha = Data.FileHash(path, budget);
        if (sha != Data.Hash(bytes) || new FileInfo(path).Length != bytes.Length)
            throw new InvalidDataException("SNLI output readback mismatch.");
        Console.WriteLine($"PASS private SNLI development only physical={physical} excluded={excluded} overlap={blocked} " +
            $"confirmedPrefix={matched} duplicateIdFamilyOrState={repeated} rows={count} families={count} " +
            $"train=0 bytes={bytes.Length} sha256={sha} frozen={FrozenRows} dataset={BiasRows.Dataset}");
    }

    internal static void SnliInputChecks(RunBudget budget)
    {
        budget.Check();
        var seen = new TrainingRow("seen", Data.Hash("old"), "1", "train", "en", MarkerQuestionType.Choice,
            "Test", "question", [new("a","first"), new("b","second"), new("c","third")], [1,0,0], Data.Hash("line"), 1);
        var fresh = seen with { RecordId = "new", Family = Data.Hash("fresh"), State = "other", Split = "development" };
        var keys = new DevelopmentKeys();
        keys.Remember(seen);
        if (!keys.Available(fresh) || keys.Available(fresh with { RecordId = seen.RecordId }) ||
            keys.Available(fresh with { Family = seen.Family }) || keys.Available(fresh with { State = " ＴEST " }) ||
            SnliLine(fresh) == SnliLine(fresh with { Target = [0,1,0] }))
            throw new InvalidDataException("SNLI development isolation check failed.");
        keys.Remember(fresh);
        if (keys.Available(fresh with { RecordId = "again", State = "new state" }))
            throw new InvalidDataException("Repeated new family accepted.");
        Console.WriteLine("PASS SNLI record, family, normalized state, repeated family and prefix label checks.");
    }
}
