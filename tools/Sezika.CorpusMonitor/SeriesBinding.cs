using System.Security.Cryptography;
using System.Text.Json;

// Private collector input. Never include this type, its paths or hashes in the web response.
internal sealed record SeriesBinding(long SeedStep, string PlanSha, string BaselineSha, string RunId,
    string Series, string LogFile = "full.log", string BaselineFile = "clean-v5.json")
{
    internal const long Total = 1_824_090;
    internal static readonly SeriesBinding Original = new(64,
        "5825ac4360207ff5eb7a21211e6dfeee5b19942b55acede72a63721d72719913",
        "bafc682005c1f58402554f296f8ad5ee532d543a56a8c215c3a8cc668c762415",
        "general-17-v5-20261218-01a28829", "/root/sezika-experiments/general-v5-20261218-01a28829/full");

    internal string Name => Series[(Series.LastIndexOf('/') + 1)..];
    internal string Stage(int index) => Series + FormattableString.Invariant($"/stage-{index:D4}");
    internal static long Target(long start) => start < 4096 ? 4096 : Math.Min(Total, start + 16_384);

    internal static SeriesBinding Load(string path, string root, bool replay, CancellationToken token)
    {
        var config = Read(path, 4096, null, token);
        foreach (var item in config.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (item.Name is not ("SeedStep" or "PlanSha" or "BaselineSha" or "RunId" or "Series" or "LogFile" or "BaselineFile"))
                throw new InvalidDataException("Unexpected series configuration field.");
        }
        string Field(string key) => config.GetProperty(key).GetString() ?? throw new InvalidDataException();
        var binding = new SeriesBinding(config.GetProperty("SeedStep").GetInt64(), Field("PlanSha"),
            Field("BaselineSha"), Field("RunId"), Field("Series"),
            config.TryGetProperty("LogFile", out _) ? Field("LogFile") : "full.log",
            config.TryGetProperty("BaselineFile", out _) ? Field("BaselineFile") : "clean-v5.json");
        binding.Validate();
        // A local read-only replay may mirror the Linux tree on another platform.
        // The DynamicUser collector sees only the read-only bind mounts under
        // /run, never the trainer's root. Ledger paths still match Series exactly.
        if (!replay && (!Path.IsPathFullyQualified(root) ||
            (root != "/run/sezika-v5-input" && Path.Combine(Path.GetFullPath(root), binding.Name) != binding.Series)))
            throw new InvalidDataException("Collector directory and pinned series disagree.");
        binding.CheckSeed(root, token);
        return binding;
    }

    internal void Validate()
    {
        static bool Sha(string text) => text.Length == 64 && text.All(char.IsAsciiHexDigitLower);
        static bool Component(string text) => text.Length is > 0 and <= 128 && text[0] != '.' &&
            text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

        // The last component has the same constraints as the Linux supervisor's freshSeries.
        if (SeedStep is < 1 or >= Total || !Sha(PlanSha) || !Sha(BaselineSha) || !Component(RunId) ||
            Series.Length is < 3 or > 320 || Series[0] != '/' || !Series[1..].Split('/', 33).All(Component) ||
            Name.Length > 64 || !Name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
            !Component(LogFile) || !LogFile.EndsWith(".log", StringComparison.Ordinal) ||
            !Component(BaselineFile) || !BaselineFile.EndsWith(".json", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid v5 series identity, seed or file names.");
    }

    internal static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Linked series input rejected.");
    }

    internal static JsonElement Read(string path, int maximum, string? sha, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException("Regular series input required.");
        using var input = File.OpenRead(path);
        if (input.Length <= 0 || input.Length > maximum) throw new InvalidDataException("Series file byte bound.");
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        if (input.Length != bytes.Length || sha != null && Convert.ToHexStringLower(SHA256.HashData(bytes)) != sha)
            throw new InvalidDataException("Series file digest differs.");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
        token.ThrowIfCancellationRequested();
        return document.RootElement.Clone();
    }

    internal Quality CheckSeed(string root, CancellationToken token)
    {
        RejectLink(root);
        var plan = Read(Path.Combine(root, "plan.json"), 65536, PlanSha, token);
        if (plan.GetProperty("SchemaVersion").GetInt32() != 5 || plan.GetProperty("RunId").GetString() != RunId ||
            plan.GetProperty("Schedule").GetString() != "source_balanced_v5" ||
            plan.GetProperty("SequenceEncoding").GetString() != "json-unicode-v1" ||
            plan.GetProperty("Seed").GetInt32() != 17 || plan.GetProperty("Epochs").GetInt32() != 1 ||
            plan.GetProperty("TrainRecords").GetInt64() != Total * 8 || plan.GetProperty("MaximumTokens").GetInt32() != 8192 ||
            plan.GetProperty("CheckpointEvery").GetInt32() != 1024 || !plan.GetProperty("ExperimentalOnly").GetBoolean())
            throw new InvalidDataException("Unexpected v5 training plan.");
        var baseline = Read(Path.Combine(root, BaselineFile), 131072, BaselineSha, token);
        if (plan.GetProperty("ExpectedGpuUuid").GetString() != baseline.GetProperty("GpuUuid").GetString() ||
            plan.GetProperty("TrainerSha256").GetString() != baseline.GetProperty("TrainerSha256").GetString() ||
            plan.GetProperty("CorpusManifestSha256").GetString() != baseline.GetProperty("Inputs").GetProperty("DataManifestSha256").GetString())
            throw new InvalidDataException("Development seed and training plan disagree.");
        return Development.Project(baseline, baseline, SeedStep, this, token);
    }
}
