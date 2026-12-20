using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sezika.QascChecks;

// A sidecar manifest records provenance and split identity before any data is
// considered for training. It deliberately does not admit data by itself.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
internal sealed record AdmissionManifest(
    string Dataset,
    string UpstreamRevision,
    string SourceUrl,
    string License,
    string RecordSchema,
    string FamilyKey,
    string AnswerField,
    string[] ModelInputFields,
    string[] ExcludedFields,
    ManifestFile[] Files,
    string Status = "candidate");

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
internal sealed record ManifestFile(string Split, string RelativePath, string Sha256, int Rows);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(AdmissionManifest))]
internal partial class AdmissionJson : JsonSerializerContext;

internal static class AdmissionManifestAudit
{
    private static readonly HashSet<string> AllowedLicenses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Apache-2.0", "MIT", "CC-BY-4.0", "CC-BY-SA-4.0", "CC-BY-NC-SA-4.0"
    };

    private static readonly HashSet<string> RequiredExcludedFields = new(StringComparer.Ordinal)
    {
        "fact1", "fact2", "combinedfact", "formatted_question", "rationale"
    };

    internal static async Task<int> FileAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length is < 1 or > 1_048_576)
            throw new InvalidDataException("Manifest size is outside the 1 MiB budget.");
        byte[] bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, token);
        return Validate(bytes, out var reason) ?
            Pass(reason) :
            Fail(reason);
    }

    internal static bool Validate(ReadOnlySpan<byte> bytes, out string reason)
    {
        reason = string.Empty;
        AdmissionManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(bytes, AdmissionJson.Default.AdmissionManifest);
        }
        catch (JsonException)
        {
            reason = "invalid_manifest_json";
            return false;
        }

        if (manifest is null || manifest.Dataset.Length is < 1 or > 128 ||
            !string.Equals(manifest.Dataset, "QASC", StringComparison.Ordinal))
            return Reject("dataset", out reason);
        if (manifest.UpstreamRevision.Length != 40 || !IsHex(manifest.UpstreamRevision))
            return Reject("upstream_revision", out reason);
        if (!Uri.TryCreate(manifest.SourceUrl, UriKind.Absolute, out var source) ||
            source.Scheme is not ("https" or "http"))
            return Reject("source_url", out reason);
        if (!AllowedLicenses.Contains(manifest.License)) return Reject("license", out reason);
        if (!string.Equals(manifest.RecordSchema, "qasc-original-jsonl-v1", StringComparison.Ordinal))
            return Reject("record_schema", out reason);
        if (!string.Equals(manifest.FamilyKey, "question.stem.normalized", StringComparison.Ordinal))
            return Reject("family_key", out reason);
        if (!string.Equals(manifest.AnswerField, "answerKey", StringComparison.Ordinal))
            return Reject("answer_field", out reason);
        if (manifest.ModelInputFields is not { Length: 2 } ||
            !manifest.ModelInputFields.Contains("question.stem", StringComparer.Ordinal) ||
            !manifest.ModelInputFields.Contains("question.choices[].text", StringComparer.Ordinal))
            return Reject("model_input_fields", out reason);
        if (manifest.ExcludedFields is null || !RequiredExcludedFields.IsSubsetOf(manifest.ExcludedFields))
            return Reject("excluded_fields", out reason);
        if (!string.Equals(manifest.Status, "candidate", StringComparison.Ordinal))
            return Reject("status", out reason);
        if (manifest.Files is not { Length: 3 }) return Reject("split_count", out reason);

        var splits = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            if (file is null || !splits.Add(file.Split) || file.Split is not ("train" or "dev" or "test"))
                return Reject("split_identity", out reason);
            if (file.RelativePath.Length is < 1 or > 512 || Path.IsPathRooted(file.RelativePath) ||
                file.RelativePath.Contains("..", StringComparison.Ordinal))
                return Reject("relative_path", out reason);
            if (file.Rows is < 1 or > 10_000 || file.Sha256.Length != 64 || !IsHex(file.Sha256))
                return Reject("file_identity", out reason);
        }
        if (!splits.SetEquals(["train", "dev", "test"])) return Reject("split_identity", out reason);
        reason = "manifest_schema_pass provenance_only training_admitted=false";
        return true;

    }

    private static bool Reject(string value, out string reason)
    {
        reason = value;
        return false;
    }

    private static bool IsHex(string value) => value.All(Uri.IsHexDigit);

    private static int Pass(string reason)
    {
        Console.WriteLine($"{reason}");
        return 0;
    }

    private static int Fail(string reason)
    {
        Console.Error.WriteLine($"manifest_rejected={reason} training_admitted=false");
        return 1;
    }
}
