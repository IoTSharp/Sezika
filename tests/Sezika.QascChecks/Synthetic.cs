using System.Text;

namespace Sezika.QascChecks;

internal static class Synthetic
{
    private const string Manifest = """
        {"dataset":"QASC","upstreamRevision":"a34ba204eb9a33b919c10cc08f4f1c8dae5ec070","sourceUrl":"https://huggingface.co/datasets/allenai/qasc","license":"CC-BY-4.0","recordSchema":"qasc-original-jsonl-v1","familyKey":"question.stem.normalized","answerField":"answerKey","modelInputFields":["question.stem","question.choices[].text"],"excludedFields":["fact1","fact2","combinedfact","formatted_question","rationale"],"files":[{"split":"train","relativePath":"train.jsonl","sha256":"b9a297b5ab55f1605c7682ffbb7042c26d7ecb9ff1e1aa5a820d4e791c8302d1","rows":8134},{"split":"dev","relativePath":"dev.jsonl","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","rows":926},{"split":"test","relativePath":"test.jsonl","sha256":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","rows":920}],"status":"candidate"}
        """;

    private const string Example = """
        {"id":"demo-1","question":{"stem":"Which tool measures temperature?","choices":[{"label":"B","text":"ruler"},{"label":"A","text":"thermometer"},{"label":"C","text":"clock"},{"label":"D","text":"compass"},{"label":"E","text":"wrench"},{"label":"F","text":"lamp"},{"label":"G","text":"brush"},{"label":"H","text":"spoon"}]},"answerKey":"A","fact1":"PRIVATE_FACT","combinedfact":"PRIVATE_COMBINATION","formatted_question":"Answer: A","rationale":"PRIVATE_EXPLANATION"}
        """;

    internal static int Run(CancellationToken token, bool tiny)
    {
        int passed = 0;
        void Check(bool condition, string name)
        {
            token.ThrowIfCancellationRequested();
            if (!condition) throw new InvalidOperationException($"FAIL {name}");
            Console.WriteLine($"PASS {name}");
            passed++;
        }
        static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);
        var audit = new Audit(token);
        Check(AdmissionManifestAudit.Validate(Bytes(Manifest), out var manifestReason) &&
            manifestReason.StartsWith("manifest_schema_pass", StringComparison.Ordinal),
            "admission manifest records provenance and split identity");
        if (!tiny)
        {
            Check(!AdmissionManifestAudit.Validate(Bytes(Manifest.Replace("CC-BY-4.0", "unknown")), out var licenseReason) &&
                licenseReason == "license", "manifest rejects unknown license");
            Check(!AdmissionManifestAudit.Validate(Bytes(Manifest.Replace("train.jsonl", "../train.jsonl")), out var pathReason) &&
                pathReason == "relative_path", "manifest rejects path traversal");
            Check(!AdmissionManifestAudit.Validate(Bytes(Manifest.Replace("candidate", "admitted")), out var statusReason) &&
                statusReason == "status", "manifest keeps training admission explicit");
        }
        Check(audit.Inspect(Split.Train, Bytes(Example), out var result) == null &&
            result is { CorrectIndex: 1, Input.Stem: "Which tool measures temperature?" } &&
            result.Input.Choices.SequenceEqual(["ruler","thermometer","clock","compass","wrench","lamp","brush","spoon"]),
            "target by label, preserve order and exclude metadata");
        string blind = Example.Replace("\"answerKey\":\"A\",", "");
        Check(new Audit(token).Inspect(Split.Test, Bytes(blind), out var probe) == null && probe?.CorrectIndex == null,
            "test without labels does not create a target");
        Check(new Audit(token).Inspect(Split.Train, Bytes(blind), out _) == "invalid_target", "training requires a target");
        if (!tiny)
        {
            void Reject(string text, string code, string name, Split split = Split.Train) =>
                Check(new Audit(token).Inspect(split, Bytes(text), out var value) == code && value == null, name);
            Reject(blind, "invalid_target", "development also requires a target", Split.Dev);
            Reject(Example.Replace("Key\":\"A", "Key\":\"Z"), "invalid_target", "unmapped answer label");
            Reject(Example.Replace("\"B\"", "\"A\""), "invalid_label", "repeated label");
            Reject(Example.Replace("spoon", "  ＲＵＬＥＲ "), "invalid_option", "normalized duplicate text");
            Reject(Example.Replace("spoon", "   "), "invalid_option", "blank text");
            Reject(Example.Replace("clock", "Answer: A"), "answer_cue", "answer in option");
            Reject(Example.Replace("Which", "Rationale: Which"), "answer_cue", "rationale in stem");
            Reject(Example.Replace("\"fact1\"", "\"answerKey\":\"H\",\"fact1\""),
                "invalid_json_or_schema", "duplicate JSON answer keys");
            Reject(Example.Replace("{\"label\":\"B\",\"text\":\"ruler\"},", ""), "shape", "missing option");
            Reject(Example.Replace("{\"label\":\"B\",\"text\":\"ruler\"}", "null"), "invalid_label", "null choice");
            Reject(new string(' ', 32769), "line_size", "line budget");
            string sameQuestion = Example.Replace("demo-1", "demo-2").Replace("Which tool", "WHICH  TOOL")
                .Replace("temperature?", "temperature.");
            string sameId = Example.Replace("temperature?", "mass?");
            Check(audit.Inspect(Split.Train, Bytes(sameId), out _) == "duplicate_id", "ID collision");
            Check(audit.Inspect(Split.Train, Bytes(sameQuestion), out _) == "duplicate_stem", "stem collision");
            Check(audit.Inspect(Split.Dev, Bytes(sameQuestion), out _) == "split_overlap", "train/dev overlap");
            Check(audit.Inspect(Split.Test, Bytes(sameId), out _) == "split_overlap", "train/test overlap");
            var scan = new Audit(token);
            scan.Scan(Split.Test, Bytes(blind + "\r\n"), 1);
            scan.Scan(Split.Dev, Bytes(Example.Replace("demo-1", "dev").Replace("temperature", "age")), 1);
            scan.Scan(Split.Train, Bytes("\uFEFF" + sameQuestion + "\n"), 1);
            Check(scan.Finish() == 1, "test stem blocks training across files");
            var missing = new Audit(token);
            missing.Scan(Split.Train, Bytes(Example), 2);
            Check(missing.Finish() == 1, "short file");
            var valid = new Audit(token);
            valid.Scan(Split.Train, Bytes(Example), 1);
            Check(valid.Finish() == 0, "bounded complete file");
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            bool cancelled = false;
            try { new Audit(stopped.Token).Scan(Split.Train, Bytes(Example), 1); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "cancel");
        }
        Console.WriteLine($"synthetic_checks={passed} real_data=NOT_RUN");
        return 0;
    }
}
