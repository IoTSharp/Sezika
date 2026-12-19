using System.Text.Json;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal static partial class CorpusWorkflow
{
    internal const string SerialFp32Mode = "serial-fp32-v1";

    // The plan digest pins the execution mode. The order digest still describes
    // the same v5 records, six-way expansion, batch boundaries and head clocks.
    private static bool UsesSerialExecution(CorpusRunPlan p) => p.ExecutionMode switch
    {
        null => false,
        SerialFp32Mode when p is { SchemaVersion: 5, Schedule: BatchSchedule } => true,
        _ => throw new InvalidDataException("Unknown execution mode or incompatible corpus schedule.")
    };

    internal static string ExecutionManifest(CorpusRunPlan p) => UsesSerialExecution(p)
        ? EncoderExperiment.Manifest : CudaFullEncoderTrainer.BackwardManifestSha256;

    private static EncoderExperiment SerialSettings() => new(GroupSize: 1, ExtraActivationBytes: 256UL << 20,
        HalfInputs: false, GlobalHeadChunk: 0, TrimLongWorkspace: false, StageMomentsFrom: 0);

    internal static CudaFullEncoderTrainer TrainingDevice(CorpusRunPlan p, CudaDevice device,
        IndependentEncoderModelPackage model, RunBudget budget)
    {
        budget.Check();
        if (!UsesSerialExecution(p))
            return new(device, model.Encoder.Config, model.Encoder.Weights,
                maximumOwnedBytes: p.MaximumOwnedBytes, cancellationToken: budget.Token);

        // Match the serial prefix trial exactly. A physical group has just one
        // example, so the source timing callback and accumulation stay in order.
        return new(device, model.Encoder.Config, model.Encoder.Weights, null, p.MaximumOwnedBytes,
            budget.Token, optimized: true, synchronizationInterval: 4, experiment: SerialSettings());
    }

    private static void RequireGradientManifest(FullEncoderGradientResult result, string expected)
    {
        if (result.BackwardManifestSha256 != expected)
            throw new InvalidDataException("GPU reverse kernels differ from the plan-bound manifest.");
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
