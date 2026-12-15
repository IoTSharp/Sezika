using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.RepositoryTrainer;
using Sezika.UnicodeAudit;

try
{
    if (args is ["check"]) { Audit.Check(); return 0; }
    if (args.Length != 7 || !int.TryParse(args[3], out var workers) || workers is < 1 or > 24 ||
        !int.TryParse(args[4], out var seconds) || seconds is < 1 or > 7200 ||
        !int.TryParse(args[5], out var rows) || rows is not (1 or Audit.PhysicalRows))
        throw new ArgumentException("Expected plan plan-sha256 fresh-report workers[1..24] seconds[1..7200] physical-rows[1|16276841] cancel-path");
    using var budget = new RunBudget(seconds, args[6]);
    Audit.Run(args[0], args[1], args[2], workers, rows, budget);
    return 0;
}
catch (OperationCanceledException) { Console.Error.WriteLine("Audit cancelled or timed out."); return 124; }
catch (Exception error) { Console.Error.WriteLine(error); return 1; }

namespace Sezika.UnicodeAudit
{
    internal sealed record Counts(string Source, string Split, long Physical, long Excluded, long Accepted,
        long Choice, long Score, long BooleanPositive, long BooleanNegative, long BooleanTies, double TrueMass,
        int MaxTokens, long Tokens);

    internal sealed record Report(string Status, string PlanSha256, string CorpusManifestSha256,
        string CorpusBindingsSha256, string LengthReportSha256, string SourcePolicySha256, string TokenizerSha256,
        string SequenceEncoding, int MaximumTokens, int Workers, int ShardEofs, long Physical, long Excluded,
        long Train, long Development, long TotalTokens, int LongestTokens, Counts[] Breakdown,
        Overlap Family, Overlap NormalizedState, Overlap OriginalTokenSequence,
        string StateKeyMethod, string StateOverlapFileSha256, double ElapsedSeconds,
        bool CompleteUnicodeScan, bool SemanticLeakageCleared, bool FormalTrainingAdmitted);

    [JsonSerializable(typeof(Report))]
    internal partial class AuditJson : JsonSerializerContext;

    internal static class Audit
    {
        internal const int PhysicalRows = 16_276_841;
        private const string Policy = "57dfc53a758ad32d7ebcc0cb3b426a80e7da40e6f24be01d1bf7bb13b31655ed";
        private const string LengthSha = "b79247245feb6644f179dd248fcf321d4719e010d3004fcc73c575b0258a4a73";

        internal static void Check()
        {
            using var budget = new RunBudget(15, null);
            var keys = new OverlapIndex();
            keys.Add(Digest.State("  Ａbc  "), 1, false);
            keys.Add(Digest.State("abc"), 2, true);
            keys.Add(Digest.State("Abc"), 2, true);
            keys.Add(Digest.State("d"), 3, true);
            keys.Add(Digest.State("d"), 3, false);
            keys.Add(Digest.State("g"), 0, false);
            keys.Add(Digest.State("g"), 16, false);
            using var writer = new StringWriter();
            if (keys.Summarize(budget.Check, writer) != new Overlap(3, 2, 2, 1, 3) ||
                !writer.ToString().Contains(Data.Hash("ABC"), StringComparison.Ordinal) ||
                Digest.Tokens([1,2,3]) == Digest.Tokens([2,1,3]))
                throw new InvalidDataException("Synthetic collision check failed.");
            var tiny = new OverlapIndex();
            Parallel.For(0, 2, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = budget.Token },
                i => tiny.Add(Digest.State("同一输入"), i, i == 1));
            if (tiny.Summarize(budget.Check) != new Overlap(1, 1, 1, 1, 1)) throw new InvalidDataException();
            Console.WriteLine("PASS synthetic normalization, multiple sources, split counts, token identity and parallel insert.");
        }

        internal static void Run(string path, string sha, string output, int workers, int limit, RunBudget budget)
        {
            var timer = Stopwatch.StartNew();
            string keys = output + ".state-overlap.sha256";
            if (Path.Exists(output) || Path.Exists(keys) || Data.FileHash(path, budget) != sha)
                throw new InvalidDataException("Fresh report paths and fixed plan SHA required.");
            var p = Assets.Read(path, CorpusWorkflowJson.Default.CorpusRunPlan);
            if (p.SchemaVersion != 3 || p.Schedule != "source_balanced_v3" || !p.ExperimentalOnly ||
                p.SequenceEncoding != "json-unicode-v1" || p.MaximumTokens != 8192 || p.TrainRecords != 14_592_720 ||
                p.LengthReportSha256 != LengthSha || Data.FileHash(p.LengthReportPath, budget) != LengthSha)
                throw new InvalidDataException("Expected the private 17-source Unicode input plan.");
            var lengths = Assets.Read(p.LengthReportPath, CorpusWorkflowJson.Default.CorpusLengthReceipt);
            var corpus = new Corpus(p.CorpusRoot, p.CorpusManifestSha256, p.CorpusBindingsSha256, budget);
            var tokenizerPath = Data.Within(p.BaseModelRoot, "tokenizer/tokenizer.json");
            if (lengths.CorpusManifestSha256 != p.CorpusManifestSha256 || lengths.CorpusBindingsSha256 != p.CorpusBindingsSha256 ||
                lengths.SourcePolicySha256 != Policy || corpus.Manifest.Shards.Length != 353 || corpus.Manifest.Pilot ||
                lengths.TokenizerSha256 != IndependentModelLoader.TokenizerSha256 || lengths.MaximumTokens != p.MaximumTokens ||
                lengths.PhysicalRows != PhysicalRows || lengths.TrainingBySource.Count != 17 ||
                Data.FileHash(tokenizerPath, budget) != lengths.TokenizerSha256)
                throw new InvalidDataException("Corpus, tokenizer or source scope mismatch.");
            CorpusLengthScan.VerifyDerived(corpus, lengths, budget);
            var policy = new CorpusSourcePolicy(Data.Within(p.CorpusRoot, "source-scope-policy.json"), Policy, budget);
            var sourceIndex = lengths.TrainingBySource.Keys.Order(StringComparer.Ordinal)
                .Select((key, index) => (key, index)).ToDictionary(pair => pair.key, pair => pair.index);
            var states = new OverlapIndex();
            var families = new OverlapIndex();
            var inputs = new OverlapIndex();
            bool full = limit == PhysicalRows;
            var shards = corpus.Manifest.Shards;
            int[] order = full ? Enumerable.Range(0, shards.Length).OrderByDescending(i => shards[i].Bytes).ToArray() :
                [Array.FindIndex(shards, s => sourceIndex.ContainsKey(s.Source))];
            var result = new Counts[order.Length];
            int next = -1, finished = 0;
            long progress = 0;
            var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = budget.Token };
            Parallel.For(0, Math.Min(order.Length, workers), options, (_, loop) =>
            {
                // One cache per worker keeps tokenization private and limits memory even for 353 shards.
                var tokenizer = new TokenizerJson(tokenizerPath, 32768, budget.Token);
                for (int attempt = 0; attempt < order.Length && !loop.ShouldExitCurrentIteration; attempt++)
                {
                    budget.Check();
                    int n = Interlocked.Increment(ref next);
                    if (n >= order.Length) break;
                    int i = order[n];
                    var shard = shards[i];
                    long physical = 0, excluded = 0, accepted = 0, choice = 0, score = 0, pos = 0, neg = 0, ties = 0, tokens = 0;
                    double mass = 0;
                    int longest = 0;
                    bool dev = shard.Split == "development";
                    foreach (var item in corpus.RowsForShard(i, budget))
                    {
                        if (loop.ShouldExitCurrentIteration) throw new OperationCanceledException();
                        if (++physical > shard.Records) throw new InvalidDataException("Shard overflow.");
                        var row = item.Row;
                        if (item.Excluded) excluded++;
                        else
                        {
                            if (policy.Failure(row) != null || !sourceIndex.TryGetValue(item.Source, out int source))
                                throw new InvalidDataException($"Unadmitted record at shard {i}, line {physical}.");
                            // BuildCore encodes every candidate separately. A permutation preserving all ID/text
                            // pairs changes neither the sum of segment lengths nor the number of special tokens.
                            var sequence = Workflow.Sequence(tokenizer, row, p.MaximumTokens, false, budget, true).Sequence;
                            int count = sequence.TokenIds.Length;
                            if (count < 2 || count > p.MaximumTokens) throw new InvalidDataException("Bad strict token length.");
                            if (choice == 0 && row.Type == MarkerQuestionType.Choice)
                            {
                                var rotated = Workflow.Sequence(tokenizer, row, p.MaximumTokens, true, budget, true).Sequence;
                                var permuted = ChoicePermutation.Permute(row, p.Seed, 0, budget);
                                if (rotated.TokenIds.Length != count ||
                                    Workflow.Sequence(tokenizer, permuted, p.MaximumTokens, false, budget, true).Sequence.TokenIds.Length != count)
                                    throw new InvalidDataException("Order changed token length.");
                            }
                            families.Add(Digest.Hash(Encoding.UTF8.GetBytes(row.Family)), source, dev);
                            states.Add(Digest.State(row.State), source, dev);
                            inputs.Add(Digest.Tokens(sequence.TokenIds), source, dev);
                            accepted++;
                            tokens += count;
                            longest = Math.Max(longest, count);
                            if (row.Type == MarkerQuestionType.Choice) choice++;
                            else if (row.Type == MarkerQuestionType.Score) score++;
                            else
                            {
                                mass += row.Target[1];
                                if (row.Target[1] > row.Target[0]) pos++;
                                else if (row.Target[1] < row.Target[0]) neg++;
                                else ties++;
                            }
                        }
                        long seen = Interlocked.Increment(ref progress);
                        if (seen == 1 || seen % 100_000 == 0 || seen == limit)
                            Console.WriteLine($"checked={seen}/{limit} shards={Volatile.Read(ref finished)}/{order.Length} seconds={timer.Elapsed.TotalSeconds:F1}");
                        if (!full) break;
                    }
                    if (full)
                    {
                        if (physical != shard.Records) throw new InvalidDataException("Unexpected shard EOF.");
                        corpus.VerifyShard(i, budget);
                        Interlocked.Increment(ref finished);
                    }
                    result[n] = new(shard.Source, shard.Split, physical, excluded, accepted, choice, score, pos, neg, ties, mass, longest, tokens);
                }
            });
            budget.Check();
            var grouped = result.GroupBy(x => (x.Source, x.Split)).Select(g => new Counts(g.Key.Source, g.Key.Split,
                g.Sum(x => x.Physical), g.Sum(x => x.Excluded), g.Sum(x => x.Accepted), g.Sum(x => x.Choice), g.Sum(x => x.Score),
                g.Sum(x => x.BooleanPositive), g.Sum(x => x.BooleanNegative), g.Sum(x => x.BooleanTies), g.Sum(x => x.TrueMass),
                g.Max(x => x.MaxTokens), g.Sum(x => x.Tokens))).OrderBy(c => c.Source, StringComparer.Ordinal)
                .ThenBy(c => c.Split, StringComparer.Ordinal).ToArray();
            long train = grouped.Where(x => x.Split == "train").Sum(x => x.Accepted);
            long devRows = grouped.Where(x => x.Split == "development").Sum(x => x.Accepted);
            long excludedRows = grouped.Sum(x => x.Excluded);
            var family = families.Summarize(budget.Check);
            if (progress != limit || train + devRows + excludedRows != limit || family.SplitOverlap != 0 ||
                full && (finished != 353 || train != lengths.Train || devRows != lengths.Development ||
                         excludedRows != lengths.ExcludedRows || family.Distinct != 2_362_071 ||
                         lengths.TrainingBySource.Any(t => grouped.Single(x => x.Source == t.Key && x.Split == "train").Accepted != t.Value)))
                throw new InvalidDataException("Split, family, source or physical denominator mismatch.");
            Overlap normalized;
            using (var writer = new StreamWriter(new FileStream(keys, FileMode.CreateNew), new UTF8Encoding(false)))
                normalized = states.Summarize(budget.Check, writer);
            var exact = inputs.Summarize(budget.Check);
            if (Data.FileHash(path, budget) != sha || Data.FileHash(p.LengthReportPath, budget) != LengthSha ||
                Data.FileHash(tokenizerPath, budget) != lengths.TokenizerSha256)
                throw new InvalidDataException("Inputs changed during audit.");
            _ = new Corpus(p.CorpusRoot, p.CorpusManifestSha256, p.CorpusBindingsSha256, budget);
            var report = new Report(full ? "PASS_unicode_strict_length_and_supplied_family_only" : "PREFIX_ONLY",
                sha, p.CorpusManifestSha256, p.CorpusBindingsSha256, LengthSha, Policy, lengths.TokenizerSha256,
                p.SequenceEncoding, p.MaximumTokens, workers, finished, progress, excludedRows, train, devRows,
                grouped.Sum(x => x.Tokens), grouped.Max(x => x.MaxTokens), grouped, family, normalized, exact,
                "sha256(utf8(upperInvariant(trim(NFKC(state)))))", Data.FileHash(keys, budget),
                timer.Elapsed.TotalSeconds, full, false, false);
            budget.Check();
            Data.WriteNew(output, report, AuditJson.Default.Report);
            Console.WriteLine($"{report.Status} max={report.LongestTokens} overlapStates={normalized.SplitOverlap} overlapInputs={exact.SplitOverlap} SHA256={Data.FileHash(output, budget)}");
        }
    }
}
