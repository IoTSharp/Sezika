using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed record FullTrainingState(
    string RunId, string PlanSha256, long Global, DateTimeOffset DeadlineUtc,
    VerifiedCheckpoint Latest, VerifiedCheckpoint? Previous, PendingTrainingStage? Pending,
    RetiredTrainingStage? Retired, int Attempts, int NoProgress, int ValidationAttempts, string? ValidationReceipt);

internal sealed record VerifiedCheckpoint(string Directory, string CheckpointSha256, string CursorSha256, long Step);
internal sealed record PendingTrainingStage(string Task, string? SystemdUnit, long Bound);
internal sealed record RetiredTrainingStage(string Task, VerifiedCheckpoint? Obsolete);
internal sealed record CheckpointPins(string Directory, string PlanPath, string CheckpointSha256,
    string CursorSha256, JsonElement Inputs);
internal sealed record CheckpointReadback(string Status, string RunId, long CompletedUpdates, long PlannedUpdates,
    string CheckpointSha256, string CursorSha256);

[JsonSerializable(typeof(FullTrainingState))]
[JsonSerializable(typeof(CheckpointPins))]
[JsonSerializable(typeof(CheckpointReadback))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class ContinuationJson : JsonSerializerContext;
