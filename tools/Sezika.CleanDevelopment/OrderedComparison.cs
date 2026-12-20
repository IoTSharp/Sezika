using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Sezika;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal sealed record OrderedRun(int Round, string Strategy, int Steps, int Tokens, double Seconds,
    double[] StepSeconds, long Groups, long Replays, string HeadSha256);
internal sealed record OrderedComparison(InputIdentity Inputs, string Binary, string Prefix, string Device,
    int Driver, int Process, ulong PeakBytes, OrderedRun[] Runs, bool FormalTrainingAdmitted = false);

[JsonSerializable(typeof(OrderedComparison))]
internal partial class OrderedComparisonJson : JsonSerializerContext;

internal static partial class CorpusWorkflow
{
    // Rotate the order to distribute warm device and time-of-run effects.
    // A fresh trainer per arm prevents cache or optimizer carry-over.
    private static int CompareOrdered(CudaDevice gpu, IndependentEncoderModelPackage model, CorpusRunPlan plan,
        EncodedBatch[] batches, InputIdentity inputs, string prefix, string output, RunBudget budget)
    {
        if (plan.TrainerSha256 is not { Length: 64 } binary)
            throw new InvalidDataException("Comparison requires the diagnostic executable identity.");
        var runs = new List<OrderedRun>();
        string[] strategies = ["serial", "cache192", "ordered192"];
        var expected = new double[batches.Length];
        int rounds = batches.Length == 2 ? 1 : 3;
        for (int round = 0; round < rounds; round++)
        for (int index = 0; index < strategies.Length; index++)
        {
            budget.Check();
            string name = strategies[(index + round) % strategies.Length];
            var experiment = new EncoderExperiment(GroupSize: name == "ordered192" ? 8 : 1,
                ShortCacheRows: name == "serial" ? 0 : 192, OrderedGroups: name == "ordered192");
            if (gpu.GetMemorySnapshot().FreeBytes < plan.MaximumOwnedBytes + (384UL << 20))
                throw new InvalidOperationException("Insufficient device headroom for comparison.");
            using (var trainer = new CudaFullEncoderTrainer(gpu, model.Encoder.Config, model.Encoder.Weights,
                null, plan.MaximumOwnedBytes, budget.Token, true, 4, experiment))
            {
                var seconds = new double[batches.Length - 1];
                long groups = 0, replays = 0;
                int tokens = 0;
                for (int i = 0; i < batches.Length; i++)
                {
                    budget.Check();
                    var batch = batches[i];
                    long start = Stopwatch.GetTimestamp();
                    var result = trainer.BackwardWeightedBatch(batch.Examples, batch.Weights, 120, budget.Token);
                    trainer.ApplyActiveAdamW(plan.EncoderRate, plan.HeadRate, plan.WeightDecay, budget.Token);
                    var time = Stopwatch.GetElapsedTime(start).TotalSeconds;
                    if (runs.Count == 0) expected[i] = result.Loss;
                    if (expected[i] != result.Loss || !double.IsFinite(result.Loss) ||
                        result.BackwardManifestSha256 != EncoderExperiment.Manifest)
                        throw new InvalidDataException($"Numerical comparison failed at {name} step {i+1}.");
                    if (i == 0)
                    {
                        groups = trainer.PhysicalGroups;
                        replays = trainer.ReplayedLayers;
                    }
                    else
                    {
                        seconds[i-1] = time;
                        tokens += result.TokenCount;
                    }
                }
                string head = Data.Hash(MemoryMarshal.AsBytes(trainer.ReadParameter("head.linear.weight").AsSpan()));
                if (runs.Count > 0 && head != runs[0].HeadSha256)
                    throw new InvalidDataException("Decision head differs across strategies.");
                runs.Add(new(round + 1, name, seconds.Length, tokens, seconds.Sum(), seconds,
                    trainer.PhysicalGroups - groups, trainer.ReplayedLayers - replays, head));
                Console.WriteLine($"round={round+1} strategy={name} tokens={tokens} seconds={seconds.Sum():F6}");
            }
            var memory = gpu.GetMemorySnapshot();
            if (memory.OwnedBytes != 0 || memory.LoadedModuleCount != 0 || memory.ReleaseFailureCount != 0 ||
                memory.PeakOwnedBytes > plan.MaximumOwnedBytes)
                throw new InvalidOperationException("Device resources or budget differ after comparison.");
        }
        var receipt = new OrderedComparison(inputs, binary, prefix, gpu.Info.Uuid, gpu.Info.DriverVersion,
            Environment.ProcessId, gpu.GetMemorySnapshot().PeakOwnedBytes, runs.ToArray());
        Data.WriteNew(Data.Within(output, "result.json"), receipt, OrderedComparisonJson.Default.OrderedComparison);
        return 0;
    }
}
