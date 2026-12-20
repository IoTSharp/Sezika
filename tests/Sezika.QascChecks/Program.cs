using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sezika.QascChecks;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            if (args is ["tiny"] or ["self-test"])
                return Synthetic.Run(stop.Token, args[0] == "tiny");
            if (args is ["manifest", var manifest])
                return await AdmissionManifestAudit.FileAsync(manifest, stop.Token);
            if (args is not ["audit", var train, var dev, var test])
            {
                Console.Error.WriteLine("Usage: tiny | self-test | manifest manifest.json | audit train.jsonl dev.jsonl test.jsonl");
                return 2;
            }
            // Read evaluation data first. No export exists, even on success.
            var audit = new Audit(stop.Token);
            await audit.FileAsync(Split.Test, test, 920);
            await audit.FileAsync(Split.Dev, dev, 926);
            await audit.FileAsync(Split.Train, train, 8134);
            return audit.Finish();
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("CANCELLED or deadline reached. No training admission.");
            return 3;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            Console.Error.WriteLine($"STOP input={e.GetType().Name} training_admitted=false");
            return 2;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }
}

internal enum Split { Train, Dev, Test }

// Original QASC JSONL, deliberately separate from the flattened HF schema.
// Only the three typed properties are read. Top-level facts, explanations and
// formatted_question never enter the model-visible object.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
internal sealed record Row(string Id, Question Question, string? AnswerKey = null);
internal sealed record Question(string Stem, Choice[] Choices);
internal sealed record Choice(string Label, string Text);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Row))]
internal partial class QascJson : JsonSerializerContext;

internal sealed record ModelInput(string Stem, string[] Choices);
internal sealed record Projected(ModelInput Input, int? CorrectIndex);

internal sealed class Audit(CancellationToken token)
{
    private static readonly QascJson Json = new(new JsonSerializerOptions(JsonSerializerOptions.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 8
    });
    private readonly Dictionary<string, Split> ids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Split> stems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> failures = new(StringComparer.Ordinal);
    private int lines, hidden;

    internal async Task FileAsync(Split split, string path, int expected)
    {
        token.ThrowIfCancellationRequested();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length is < 1 or > 16777216) throw new InvalidDataException("Unsupported file size.");
        byte[] bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, token);
        if (file.Length != bytes.Length) throw new InvalidDataException("Length changed.");
        Scan(split, bytes, expected);
    }

    internal void Scan(Split split, ReadOnlySpan<byte> bytes, int expected)
    {
        if (expected is < 1 or > 10000 || bytes.Length is < 1 or > 16777216)
            throw new InvalidDataException("Input budget.");
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        int count = 0;
        for (; !bytes.IsEmpty && count < 10000; count++)
        {
            token.ThrowIfCancellationRequested();
            int newline = bytes.IndexOf((byte)'\n');
            var line = newline < 0 ? bytes : bytes[..newline];
            if (line.Length > 0 && line[^1] == '\r') line = line[..^1];
            bytes = newline < 0 ? [] : bytes[(newline + 1)..];
            lines++;
            string? reason = Inspect(split, line, out _);
            if (reason != null) Fail(split, count + 1, reason);
            if ((count + 1) % 1000 == 0) Console.WriteLine($"scan={split} rows={count+1}");
        }
        if (!bytes.IsEmpty) throw new InvalidDataException("Line limit.");
        if (count != expected) Fail(split, count, "unexpected_rows");
        Console.WriteLine($"split={split} rows={count} expected={expected}");
    }

    private void Fail(Split split, int row, string reason)
    {
        if (!failures.ContainsKey(reason)) Console.WriteLine($"first_issue={reason} split={split} line={row}");
        failures[reason] = failures.GetValueOrDefault(reason) + 1;
    }

    internal int Finish()
    {
        foreach (var pair in failures.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            Console.WriteLine($"issue={pair.Key} count={pair.Value}");
        }
        Console.WriteLine($"rows={lines} test_without_target={hidden} structural_pass={failures.Count == 0} training_admitted=false");
        return failures.Count == 0 ? 0 : 1;
    }

    private static string Normalize(string value) =>
        string.Join(' ', value.Normalize(NormalizationForm.FormKC).Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static bool HasAnswerCue(string key) =>
        key.Contains("ANSWER:", StringComparison.Ordinal) || key.Contains("CORRECT ANSWER IS ", StringComparison.Ordinal) ||
        key.Contains("RATIONALE:", StringComparison.Ordinal) || key.Contains("EXPLANATION:", StringComparison.Ordinal);

    internal string? Inspect(Split split, ReadOnlySpan<byte> line, out Projected? projected)
    {
        token.ThrowIfCancellationRequested();
        projected = null;
        if (line.Length is < 1 or > 32768) return "line_size";
        Row? row;
        try { row = JsonSerializer.Deserialize(line, Json.Row); }
        catch (JsonException) { return "invalid_json_or_schema"; }
        if (row is not { Id.Length: > 0 and <= 256, Question.Stem.Length: > 0 and <= 4096,
                        Question.Choices.Length: 8 }) return "shape";
        string id = Normalize(row.Id);
        string stem = Normalize(row.Question.Stem).TrimEnd('?', '.', '!', ' ');
        if (id.Length == 0 || stem.Length == 0) return "empty_input";
        if (HasAnswerCue(stem)) return "answer_cue";
        var labels = new HashSet<char>();
        var texts = new HashSet<string>(StringComparer.Ordinal);
        var options = new string[8];
        int? answer = null;
        for (int i = 0; i < 8; i++)
        {
            var choice = row.Question.Choices[i];
            if (choice is not { Label.Length: 1, Text.Length: > 0 and <= 1024 } ||
                choice.Label[0] is < 'A' or > 'H' || !labels.Add(choice.Label[0])) return "invalid_label";
            string text = Normalize(choice.Text);
            if (text.Length == 0 || !texts.Add(text)) return "invalid_option";
            if (HasAnswerCue(text)) return "answer_cue";
            if (choice.Label == row.AnswerKey) answer = i;
            options[i] = choice.Text;
        }
        if (answer == null && (split != Split.Test || !string.IsNullOrEmpty(row.AnswerKey))) return "invalid_target";
        if (ids.TryGetValue(id, out var byId) && byId != split ||
            stems.TryGetValue(stem, out var byStem) && byStem != split) return "split_overlap";
        if (ids.ContainsKey(id)) return "duplicate_id";
        if (stems.ContainsKey(stem)) return "duplicate_stem";
        ids.Add(id, split);
        stems.Add(stem, split);
        if (answer == null) hidden++;
        projected = new(new(row.Question.Stem, options), answer);
        return null;
    }
}
