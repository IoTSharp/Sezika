using System.Text.Json;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal static partial class CorpusWorkflow
{
    internal const string SerialFp32Mode = "serial-fp32-v1";
    internal const string OrderedFp32Mode = "ordered-fp32-v1";
    internal const string AdaptiveFp32Mode = "ordered-adaptive-fp32-v1";
    private static bool IsOrdered(CorpusRunPlan p) => p.ExecutionMode is OrderedFp32Mode or AdaptiveFp32Mode;

    // The plan digest pins the execution mode. The order digest still describes
    // the same v5 records, six-way expansion, batch boundaries and head clocks.
    private static bool UsesOptimizedExecution(CorpusRunPlan p) => p.ExecutionMode switch
    {
        null when p.SourceManifestSha256 is null => false,
        SerialFp32Mode when p is { SchemaVersion: 5, Schedule: BatchSchedule, SourceManifestSha256: null } => true,
        OrderedFp32Mode or AdaptiveFp32Mode when p is { SchemaVersion: 5, Schedule: BatchSchedule, SequenceEncoding: "json-unicode-v1",
            SourceManifestSha256: { Length: 64 } sha } && sha.All(char.IsAsciiHexDigit) => true,
        _ => throw new InvalidDataException("Unknown execution mode or incompatible corpus schedule.")
    };

    internal static string ExecutionManifest(CorpusRunPlan p) => UsesOptimizedExecution(p)
        ? EncoderExperiment.Manifest : CudaFullEncoderTrainer.BackwardManifestSha256;

    private static EncoderExperiment SerialSettings() => new(GroupSize: 1, ExtraActivationBytes: 256UL << 20,
        HalfInputs: false, GlobalHeadChunk: 0, TrimLongWorkspace: false, StageMomentsFrom: 0);

    private static EncoderExperiment OrderedSettings() => new(GroupSize: 8, ExtraActivationBytes: 256UL << 20,
        HalfInputs: false, GlobalHeadChunk: 0, TrimLongWorkspace: false, StageMomentsFrom: 0,
        ShortCacheRows: 192, OrderedGroups: true);

    private static EncoderExperiment ExecutionSettings(CorpusRunPlan p) => p.ExecutionMode switch
    {
        SerialFp32Mode => SerialSettings(),
        OrderedFp32Mode => OrderedSettings(),
        AdaptiveFp32Mode => OrderedSettings() with
            { ShortCacheRows = 256, ExtraActivationBytes = 768UL << 20, AdaptiveActivations = true },
        _ => throw new InvalidDataException("No optimized training configuration for this execution mode.")
    };

    internal static CudaFullEncoderTrainer TrainingDevice(CorpusRunPlan p, CudaDevice device,
        IndependentEncoderModelPackage model, RunBudget budget)
    {
        budget.Check();
        if (!UsesOptimizedExecution(p))
            return new(device, model.Encoder.Config, model.Encoder.Weights,
                maximumOwnedBytes: p.MaximumOwnedBytes, cancellationToken: budget.Token);

        // The optimized paths use the same PTX. Their plan and executable
        // identities bind distinct host-side grouping and cache settings.
        return new(device, model.Encoder.Config, model.Encoder.Weights, null, p.MaximumOwnedBytes,
            budget.Token, optimized: true, synchronizationInterval: 4,
            experiment: ExecutionSettings(p));
    }

    private static void RequireGradientManifest(FullEncoderGradientResult result, string expected)
    {
        if (result.BackwardManifestSha256 != expected)
            throw new InvalidDataException("GPU reverse kernels differ from the plan-bound manifest.");
    }

    private static void CheckOrderedMode(CorpusRunPlan parent, CorpusRunPlan ordered, RunBudget budget)
    {
        budget.Check();
        var json = CorpusWorkflowJson.Default.CorpusRunPlan;
        string prior = JsonSerializer.Serialize(parent,json);
        string next = JsonSerializer.Serialize(ordered,json);
        if (prior.Contains(nameof(CorpusRunPlan.SourceManifestSha256), StringComparison.Ordinal) ||
            JsonSerializer.Deserialize(prior,json) != parent || JsonSerializer.Deserialize(next,json) != ordered ||
            OrderedSettings() != new EncoderExperiment(GroupSize: 8, ShortCacheRows: 192, OrderedGroups: true) ||
            RecordsAt(ordered,78_627) != 629_016 || GlobalUpdates(ordered) != 1_824_090 ||
            ExecutionManifest(ordered) != ExecutionManifest(parent) || Algorithm(ordered) != Algorithm(parent))
            throw new InvalidDataException("Ordered execution changed the legacy binding or data schedule.");
        CorpusRunPlan[] invalid = [
            ordered with { SourceManifestSha256 = null }, ordered with { SourceManifestSha256 = new('z',64) },
            ordered with { ExecutionMode = SerialFp32Mode }, ordered with { TrainerSha256 = parent.TrainerSha256 },
            ordered with { CorpusManifestSha256 = new('0',64) }, ordered with { CheckpointEvery = 2048 },
            ordered with { SequenceEncoding = null }
        ];
        foreach (var bad in invalid)
        {
            budget.Check();
            try { SameRecipe(parent,bad,OrderedFp32Mode); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("Invalid ordered upgrade was accepted.");
        }
        var first = new FullEncoderExample([1,2],[0,1],MarkerQuestionType.Boolean,[1f,0f]);
        var second = first with { Ids = [1,2,3,4] };
        var batch = new EncodedBatch([first,second,first],[1,1,1],["a","b","a"],
            new(StringComparer.Ordinal) { ["a"] = new(2,0,0,1), ["b"] = new(1,0,0,1) }, false);
        EstimateSourceTimes(batch,8,4,budget);
        if (batch.Counts["a"] != new SourceTiming(2,4,2,1){ Examples=2 } ||
            batch.Counts["b"] != new SourceTiming(1,4,2,1){ Examples=1 })
            throw new InvalidDataException("Mixed-source timing attribution changed.");
        Console.WriteLine($"PASS_ordered_fp32_plan_only rejected={invalid.Length} source_timing={OrderedTimingBasis} gpu=NOT_RUN");
    }

    private static void CheckAdaptiveMode(CorpusRunPlan previous, CorpusRunPlan next, RunBudget budget)
    {
        var expected = new EncoderExperiment(GroupSize: 8, ShortCacheRows: 256,
            OrderedGroups: true, ExtraActivationBytes: 768UL << 20, AdaptiveActivations: true);
        var json = CorpusWorkflowJson.Default.CorpusRunPlan;
        if (!IsOrdered(next) || ExecutionSettings(previous) != OrderedSettings() ||
            ExecutionSettings(next) != expected || RecordsAt(next, 622592) != 4980736 ||
            GlobalUpdates(next) != 1824090 || next.CheckpointEvery != 1024 ||
            JsonSerializer.Deserialize(JsonSerializer.Serialize(next, json), json) != next)
            throw new InvalidDataException("Adaptive training settings or resume contract differ.");
        CorpusRunPlan[] invalid = [
            next with { SourceManifestSha256 = null }, next with { SourceManifestSha256 = previous.SourceManifestSha256 },
            next with { SourceManifestSha256 = new('z', 64) }, next with { ExecutionMode = OrderedFp32Mode },
            next with { TrainerSha256 = previous.TrainerSha256 }, next with { CheckpointEvery = 2048 },
            next with { MaximumOwnedBytes = 16UL << 30 }, next with { SequenceEncoding = null }
        ];
        foreach (var bad in invalid)
        {
            budget.Check();
            try { SameRecipe(previous,bad,AdaptiveFp32Mode); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("Invalid adaptive upgrade accepted.");
        }
        Console.WriteLine($"PASS_adaptive_fp32_plan_only rejected={invalid.Length} GPU=NOT_RUN");
    }

    internal static void CheckSerialMode(RunBudget budget)
    {
        budget.Check();
        var original = new CorpusRunPlan(5, "test-v5", "unused", new('0',64), new('0',64), "unused", new('0',64),
            "unused", new('0',40), new('0',40), new('0',40), 17, 1, 14_592_720, 8192, 1024, 32, 1e-5f, 1e-3f,
            0.01f, 14UL << 30, new('0',32), true) { Schedule = BatchSchedule, SequenceEncoding = "json-unicode-v1" };
        var serial = original with { ExecutionMode = SerialFp32Mode };
        var json = CorpusWorkflowJson.Default.CorpusRunPlan;
        var legacyBytes = JsonSerializer.Serialize(original, json);
        var serialBytes = JsonSerializer.Serialize(serial, json);
        if (legacyBytes.Contains(nameof(CorpusRunPlan.ExecutionMode), StringComparison.Ordinal) ||
            JsonSerializer.Deserialize(legacyBytes, json) != original || JsonSerializer.Deserialize(serialBytes, json) != serial ||
            Algorithm(original) != Algorithm(serial) || GlobalUpdates(serial) != 1_824_090 ||
            RecordsAt(serial, 64) != 512 || CursorVersion(serial) != 2 ||
            ExecutionManifest(original) != CudaFullEncoderTrainer.BackwardManifestSha256 ||
            ExecutionManifest(serial) != EncoderExperiment.Manifest || ExecutionManifest(serial) == ExecutionManifest(original) ||
            SerialSettings() != new EncoderExperiment(GroupSize: 1))
            throw new InvalidDataException("Serial FP32 plan or legacy execution contract changed.");

        void Reject(Action action)
        {
            budget.Check();
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Incompatible training mode or kernel manifest was accepted.");
        }

        var result = new FullEncoderGradientResult(1, 8, 2, 0, EncoderExperiment.Source, EncoderExperiment.Manifest);
        RequireGradientManifest(result, ExecutionManifest(serial));
        Reject(() => RequireGradientManifest(result, ExecutionManifest(original)));
        Reject(() => RequireGradientManifest(result with { BackwardManifestSha256 = ExecutionManifest(original) },
            ExecutionManifest(serial)));
        Reject(() => Algorithm(serial with { SchemaVersion = 4, Schedule = WeightedSchedule }));
        Reject(() => Algorithm(serial with { ExecutionMode = "" }));
        Reject(() => Algorithm(serial with { ExecutionMode = "serial-fp32-v2" }));
        budget.Check();
        Console.WriteLine($"PASS_serial_fp32_plan_only legacy={ExecutionManifest(original)} serial={ExecutionManifest(serial)} gpu=NOT_RUN");
    }
}
