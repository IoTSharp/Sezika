using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Sezika.Cuda;

namespace Sezika.RepositoryTrainer;

internal static partial class CorpusWorkflow
{
    // Snapshot counts original records. The three clocks and the outer receipt
    // count committed optimizer batches, including a possible short final batch.
    private static string SaveTrial(string output, RunPlan storage, InputIdentity inputs,
        CudaFullEncoderTrainer trainer, CorpusScheduleCursor cursor, RunBudget budget)
    {
        budget.Check();
        long steps = trainer.CompletedUpdates;
        var heads = trainer.CompletedHeadUpdates;
        heads.Validate(steps);
        if (cursor.SchemaVersion != 3 || !cursor.Algorithm.StartsWith(BatchSchedule + ";", StringComparison.Ordinal) ||
            cursor.TrainingRecordsPerEpoch is < 2 or > MaximumRecords || cursor.PlannedEpochs is < 1 or > 16 ||
            steps < 1 || steps >= storage.MaximumUpdates || cursor.Heads is { } existing && existing != heads)
            throw new InvalidDataException("Expected an unfinished v5 trial at a committed batch boundary.");
        long epochSteps = (cursor.TrainingRecordsPerEpoch + CorpusBatch.Size - 1) / CorpusBatch.Size;
        if (storage.MaximumUpdates != epochSteps * cursor.PlannedEpochs || cursor.Epoch != steps / epochSteps ||
            cursor.WithinEpoch != steps % epochSteps * CorpusBatch.Size ||
            cursor.Completed != cursor.Epoch * cursor.TrainingRecordsPerEpoch + cursor.WithinEpoch)
            throw new InvalidDataException("Trial schedule and AdamW step disagree.");

        var schedule = cursor with { Heads = heads };
        string root = Data.Within(output, "checkpoint");
        string checkpoint = Assets.SaveCheckpoint(root, storage, inputs, trainer, budget,
            CorpusSchedule.Hash(schedule), activeHeads: true);
        string sha = Data.FileHash(checkpoint, budget);
        var receipt = new CorpusCursorReceipt(2, storage.RunId, inputs, steps, schedule.Epoch,
            schedule.WithinEpoch, schedule.TrainingRecordsPerEpoch, schedule.PlannedEpochs, sha,
            schedule.Algorithm) { Schedule = schedule };
        // Use the trainer's atomic last marker, after the tensor hashes have been read back.
        SaveCursor(Data.Within(root, "corpus-cursor.json"), receipt, budget);
        return sha;
    }

    private static CorpusScheduleCursor RestoreTrial(string checkpointDir, string expectedSha, CorpusRunPlan plan,
        RunPlan storage, InputIdentity inputs, CudaFullEncoderTrainer trainer, RunBudget budget)
    {
        budget.Check();
        if (plan.SchemaVersion != 5 || plan.Schedule != BatchSchedule || storage != StoragePlan(plan) ||
            trainer.CompletedUpdates != 0 || expectedSha is not { Length: 64 })
            throw new InvalidDataException("Expected a fresh trainer and the original v5 trial plan.");
        string checkpoint = Data.Within(checkpointDir, "checkpoint.json");
        string marker = Data.Within(checkpointDir, "corpus-cursor.json");
        using var checkpointLock = File.OpenRead(checkpoint);
        using var markerLock = File.OpenRead(marker);
        if (checkpointLock.Length > 1048576 || markerLock.Length > 1048576 ||
            Data.FileHash(checkpoint, budget) != expectedSha)
            throw new InvalidDataException("Trial checkpoint receipt differs from the pinned SHA.");

        // The caller recomputes inputs from this process's plan, order and data.
        // Resume compares that identity with both receipts before validating
        // physical positions, active clocks, schedule binding and tensor digests.
        long steps = Resume(checkpointDir, plan, inputs, budget);
        var cursor = Assets.Read(marker, CorpusWorkflowJson.Default.CorpusCursorReceipt);
        if (cursor.CheckpointReceiptSha256 != expectedSha || cursor.Schedule is not { } schedule ||
            schedule.Heads is not { } heads || schedule.Completed != RecordsAt(plan, steps))
            throw new InvalidDataException("Missing v5 heads or inconsistent physical trial cursor.");
        Assets.Restore(checkpointDir, storage, inputs, trainer, budget, heads);
        budget.Check();
        if (trainer.CompletedUpdates != steps || trainer.CompletedHeadUpdates != heads)
            throw new InvalidDataException("Restored trial clocks differ.");
        return schedule;
    }

    // Hash live GPU state independently of checkpoint files. Follow TensorFile's
    // payload ordering and little-endian F32 bits, retaining one tensor at a time.
    private static string TrialStateSha(CudaFullEncoderTrainer trainer, RunBudget budget)
    {
        budget.Check();
        var parameters = trainer.Parameters;
        // Four shared parameters plus six per layer except the first attention norm.
        if (!BitConverter.IsLittleEndian || parameters.Count != 3 + 6 * trainer.Config.LayerCount ||
            parameters.Count > 135)
            throw new InvalidDataException("Unexpected trial tensor count or byte order.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("sezika-trial-state-v1"u8);
        void Number(long value)
        {
            Span<byte> bytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            hash.AppendData(bytes);
        }
        Number(trainer.CompletedUpdates);
        Number(trainer.CompletedHeadUpdates.Choice);
        Number(trainer.CompletedHeadUpdates.Boolean);
        Number(trainer.CompletedHeadUpdates.Score);
        Number(parameters.Count);
        int done = 0;
        void Tensor(FullEncoderParameter p, FullEncoderStateKind kind)
        {
            budget.Check();
            if (p.Elements is < 1 or > 200_000_000 || p.Shape.Length is < 1 or > 2)
                throw new InvalidDataException("Invalid trial parameter extent.");
            var name = Encoding.UTF8.GetBytes(p.Name);
            Number(name.Length);
            hash.AppendData(name);
            Number((int)kind);
            Number(p.Shape.Length);
            foreach (int dimension in p.Shape) Number(dimension);
            var values = trainer.ReadState(p.Name, kind);
            try
            {
                if (values.Length != p.Elements) throw new InvalidDataException("Trial state shape changed.");
                for (int start = 0; start < values.Length; start += 262144)
                {
                    budget.Check();
                    var chunk = values.AsSpan(start, Math.Min(262144, values.Length - start));
                    hash.AppendData(MemoryMarshal.AsBytes(chunk));
                }
            }
            finally { Array.Clear(values); }
            done++;
            if (done % 45 == 0 || done == 3 * parameters.Count)
                Console.WriteLine($"trial state tensors={done}/{3 * parameters.Count}");
        }
        foreach (var p in parameters) Tensor(p, FullEncoderStateKind.Weight);
        foreach (var p in parameters)
        {
            Tensor(p, FullEncoderStateKind.FirstMoment);
            Tensor(p, FullEncoderStateKind.SecondMoment);
        }
        budget.Check();
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
