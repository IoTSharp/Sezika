using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sezika;

namespace Sezika.Tests;

internal static class IndependentMarkerHeadChecks
{
    public static void Run(Action<bool, string> check, Action<Action, string, string> expectCode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var examples = new[]
        {
            Example("choice-zh", MarkerQuestionType.Choice, "zh", [[1f, 0f], [0f, 1f], [-1f, 0f]], 0),
            Example("score-en", MarkerQuestionType.Score, "en", [[0f, -1f], [1f, 0f], [0f, 1f]], 2),
            Example("boolean-zh", MarkerQuestionType.Boolean, "zh", [[-1f, 0f], [1f, 0f]], 1),
        };
        var identity = new MarkerFeatureIdentity("sezika/marker-check", new string('A', 64),
            new string('B', 64), new string('C', 64), 2);
        var set = new MarkerFeatureSet(identity, examples);
        var weights = new[] { 0.25f, -0.1f, -0.2f, 0.3f, 0.15f, -0.05f };
        foreach (var example in examples)
        {
            deadline.Token.ThrowIfCancellationRequested();
            var analytic = new LinearMarkerHead(2, weights).Gradient(example);
            for (var index = 0; index < weights.Length; index++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var plus = (float[])weights.Clone();
                var minus = (float[])weights.Clone();
                plus[index] += 0.001f;
                minus[index] -= 0.001f;
                var numeric = (new LinearMarkerHead(2, plus).Gradient(example).Loss -
                    new LinearMarkerHead(2, minus).Gradient(example).Loss) / 0.002;
                check(Math.Abs(numeric - analytic.WeightGradient[index]) < 0.0001,
                    $"{example.Type} analytic marker gradient {index}");
            }
            check(Math.Abs(analytic.Probabilities.Sum() - 1d) < 1e-12, $"{example.Type} softmax sum");
        }

        var two = new MarkerTrainingOptions(17, 2, 0.05f, TimeSpan.FromSeconds(10));
        var four = two with { MaxSteps = 4 };
        var updates = new List<MarkerTrainingProgress>();
        var first = IndependentMarkerHeadTrainer.Train(set, two, progress: updates.Add, cancellationToken: deadline.Token);
        var full = IndependentMarkerHeadTrainer.Train(set, four, cancellationToken: deadline.Token);
        check(updates.Count == 3 && first.CompletedSteps == 2 && full.CompletedSteps == 4,
            "bounded deterministic training progress");
        check(first.Head.CopyWeights().Any(value => value != 0), "three-row head parameters update");

        var tokenizerDirectory = Path.Combine(Path.GetTempPath(), $"sezika-decision-v1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tokenizerDirectory);
        try
        {
            var tokenizerPath = Path.Combine(tokenizerDirectory, "tokenizer.json");
            File.WriteAllText(tokenizerPath, TinyTokenizerJson());
            var tokenizer = new TokenizerJson(tokenizerPath, deadline.Token);
            var parsedRequest = IndependentDecisionV1Parser.Parse(Encoding.UTF8.GetBytes("{\"schema_version\":1,\"model_id\":\"sezika/decision-v1-test\",\"state\":{\"text\":\"x\"},\"questions\":[{\"id\":\"intent\",\"type\":\"choice\",\"instruction\":\"choose\",\"candidates\":[{\"id\":\"a\",\"text\":\"first\"},{\"id\":\"b\",\"text\":\"second\"}]}] }"));
            check(parsedRequest.Questions.Count == 1 && parsedRequest.Questions[0] is IndependentChoiceQuestion,
                "decision-v1 strict JSON parser materializes typed question");
            expectCode(() => IndependentDecisionV1Parser.Parse(Encoding.UTF8.GetBytes("{\"schema_version\":1,\"schema_version\":1,\"model_id\":\"sezika/x\",\"state\":\"x\",\"questions\":[]}")),
                "decision_duplicate_property", "decision-v1 duplicate property rejected");
            expectCode(() => IndependentDecisionV1Parser.Parse(Encoding.UTF8.GetBytes("{\"schema_version\":1,\"model_id\":\"sezika/x\",\"state\":\"x\",\"questions\":[],\"extra\":1}")),
                "decision_v1_unknown_property", "decision-v1 unknown property rejected");
            expectCode(() => IndependentDecisionV1Parser.Parse(Encoding.UTF8.GetBytes("{\"schema_version\":\"1\",\"model_id\":\"sezika/x\",\"state\":\"x\",\"questions\":[{\"id\":\"q\",\"type\":\"choice\",\"instruction\":\"i\",\"candidates\":[{\"id\":\"a\",\"text\":\"a\"},{\"id\":\"b\",\"text\":\"b\"}]}]}")),
                "decision_v1_invalid_json", "decision-v1 wrong schema_version type is structured");
            expectCode(() => IndependentDecisionV1Parser.Parse(Encoding.UTF8.GetBytes("{\"schema_version\":1,\"state\":\"x\",\"questions\":[{\"id\":\"q\",\"type\":\"choice\",\"instruction\":\"i\",\"candidates\":[{\"id\":\"a\",\"text\":\"a\"},{\"id\":\"b\",\"text\":\"b\"}]}]}")),
                "decision_v1_text_invalid", "decision-v1 missing required identity is structured");
            using var stateDocument = JsonDocument.Parse("{\"text\":\"x\"}");
            var choice = new IndependentChoiceQuestion("intent", "choose", [
                new IndependentChoiceCandidate("a", "first"), new IndependentChoiceCandidate("b", "second")]);
            var request = new IndependentDecisionRequest(1, "sezika/decision-v1-test", stateDocument.RootElement.Clone(), [choice]);
            var sequence = IndependentDecisionV1SequenceBuilder.Build(tokenizer, request, choice,
                new IndependentDecisionSequenceOptions { MaxTokens = 512 }, deadline.Token);
            check(sequence.TokenIds[0] == tokenizer.BosId && sequence.TokenIds[^1] == tokenizer.EosId &&
                sequence.MarkerPositions.Length == 2 && sequence.MarkerPositions[0] < sequence.MarkerPositions[1],
                "decision-v1 strict sequence preserves BOS/EOS and marker order");
            check(sequence.TokenIds[sequence.MarkerPositions[0]] == tokenizer.MaskId &&
                sequence.TokenIds[sequence.MarkerPositions[1]] == tokenizer.MaskId,
                "decision-v1 marker IDs are explicit and text-independent");
            var featureIdentity = new MarkerFeatureIdentity("sezika/decision-v1-test", new string('E', 64),
                new string('T', 64), new string('D', 64), 2);
            var exported = IndependentMarkerFeatureExporter.Export(tokenizer, new TestEncoder(), featureIdentity,
                request, choice, "record-1", "en", 1, new IndependentDecisionSequenceOptions { MaxTokens = 512 }, deadline.Token);
            check(exported.TokenIds.SequenceEqual(sequence.TokenIds) && exported.MarkerPositions.SequenceEqual(sequence.MarkerPositions) &&
                exported.Features.Length == 2 && exported.Features[0].Length == 2 && exported.Features[1][0] > 0,
                "complete-sequence marker feature export");
            expectCode(() => IndependentMarkerFeatureExporter.Export(tokenizer, new TestEncoder(), featureIdentity,
                request, choice, "mismatch", "en", 1, new() { PreserveUnicode = true }, deadline.Token),
                "training_identity_invalid", "Unicode export rejects mismatched feature identity");

            // The runtime smoke uses a tiny real ModernBERT encoder so this
            // verifies package/head ownership and marker scoring, rather than
            // only testing the feature exporter with a fixture encoder.
            var runtimeModelId = request.ModelId;
            var runtimeEncoderHash = new string('A', 64);
            var runtimeTokenizerHash = new string('B', 64);
            var runtimeDataHash = new string('D', 64);
            var runtimeIdentity = new MarkerFeatureIdentity(runtimeModelId, runtimeEncoderHash,
                runtimeTokenizerHash, runtimeDataHash, 2);
            var runtimePackage = new IndependentEncoderModelPackage
            {
                ModelId = runtimeModelId,
                SourceModelId = "synthetic/runtime-smoke",
                Revision = "runtime-smoke-v1",
                License = "MIT",
                EncoderSha256 = runtimeEncoderHash,
                TokenizerSha256 = runtimeTokenizerHash,
                Tokenizer = tokenizer,
                Encoder = TinyModernBertEncoder(deadline.Token),
                EstimatedResidentBytes = 0,
            };
            var runtimeHead = new IndependentMarkerHeadAsset(runtimeIdentity, new string('F', 64), 7, 0.1f, 1, 0.5d,
                new LinearMarkerHead(2, [0.1f, 0f, -0.1f, 0f, 0f, 0f]), new string('C', 64));
            using (var runtime = new IndependentDecisionV1Runtime(runtimePackage, runtimeHead,
                       new IndependentDecisionRuntimeOptions { MaxTokens = 512, Deadline = TimeSpan.FromSeconds(5) }))
            {
                var runtimeResponse = runtime.Evaluate(request, deadline.Token);
                var runtimeAnswer = runtimeResponse.Answers.Single();
                check(runtimeResponse.ModelId == runtimeModelId && runtimeResponse.EncoderSha256 == runtimeEncoderHash &&
                    runtimeResponse.TokenizerSha256 == runtimeTokenizerHash && runtimeAnswer.CandidateIds.SequenceEqual(["a", "b"]) &&
                    runtimeAnswer.Probabilities.Count == 2 && runtimeAnswer.Probabilities.All(double.IsFinite) &&
                    Math.Abs(runtimeAnswer.Probabilities.Sum() - 1d) < 1e-12 && runtimeResponse.Status == "uncalibrated",
                    "independent decision-v1 runtime evaluates finite typed response");
                runtime.Dispose();
                try
                {
                    runtime.Evaluate(request, deadline.Token);
                    throw new InvalidOperationException("Disposed independent runtime accepted an evaluation.");
                }
                catch (ObjectDisposedException)
                {
                    check(true, "disposed independent decision-v1 runtime fails closed");
                }
            }

            expectCode(() => IndependentDecisionV1SequenceBuilder.Build(tokenizer,
                request with { ModelId = "convaiinnovations/laya-multilingual" }, choice,
                cancellationToken: deadline.Token), "decision_v1_identity_invalid", "decision-v1 rejects legacy model identity");
            using var longStateDocument = JsonDocument.Parse("\"aaaaaaaaaaaaaaaaaaaaaaaa\"");
            var tooLong = request with { State = longStateDocument.RootElement.Clone() };
            expectCode(() => IndependentDecisionV1SequenceBuilder.Build(tokenizer, tooLong, choice,
                new IndependentDecisionSequenceOptions { MaxTokens = 8 }, deadline.Token),
                "decision_v1_token_budget_exceeded", "decision-v1 strict token budget rejects truncation");
        }
        finally
        {
            if (Path.GetDirectoryName(tokenizerDirectory) == Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) &&
                Path.GetFileName(tokenizerDirectory).StartsWith("sezika-decision-v1-", StringComparison.Ordinal) &&
                Directory.Exists(tokenizerDirectory)) Directory.Delete(tokenizerDirectory, recursive: true);
        }

        var directory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"sezika-marker-check-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "training.checkpoint");
            var sha256 = MarkerTrainingCheckpoint.SaveNew(path, first, deadline.Token);
            var restored = MarkerTrainingCheckpoint.Load(path, set, sha256, deadline.Token);
            var resumed = IndependentMarkerHeadTrainer.Train(set, four, restored, cancellationToken: deadline.Token);
            check(resumed.Head.CopyWeights().SequenceEqual(full.Head.CopyWeights()),
                "checkpoint restore reproduces uninterrupted SGD");
            var headPath = Path.Combine(directory, "head.asset");
            var headHash = IndependentMarkerHeadAssetStore.SaveNew(headPath, first, deadline.Token);
            var asset = IndependentMarkerHeadAssetStore.Load(headPath, first.Identity, first.FeatureSha256, headHash, deadline.Token);
            check(asset.Head.CopyWeights().SequenceEqual(first.Head.CopyWeights()) && asset.Identity == first.Identity,
                "independent inference head asset round trip");
            var unicodeIdentity = identity with { SequenceEncoding = IndependentSequenceEncoding.JsonUnicodeV1 };
            var unicodeSet = set with { Identity = unicodeIdentity };
            var unicodeState = IndependentMarkerHeadTrainer.Train(unicodeSet, two, cancellationToken: deadline.Token);
            check(unicodeState.FeatureSha256 != first.FeatureSha256, "feature digest binds encoding even for identical synthetic rows");
            var unicodePath = Path.Combine(directory, "unicode.checkpoint");
            var unicodeHash = MarkerTrainingCheckpoint.SaveNew(unicodePath, unicodeState, deadline.Token);
            var unicodeRestored = MarkerTrainingCheckpoint.Load(unicodePath, unicodeSet, unicodeHash, deadline.Token);
            check(unicodeRestored.Identity == unicodeIdentity, "Unicode SGD checkpoint retains encoding");
            expectCode(() => MarkerTrainingCheckpoint.Load(unicodePath, set, unicodeHash, deadline.Token),
                "training_resume_mismatch", "legacy training cannot resume a Unicode checkpoint");
            var unicodeHeadPath = Path.Combine(directory, "unicode.asset");
            var unicodeHeadHash = IndependentMarkerHeadAssetStore.SaveNew(unicodeHeadPath, unicodeRestored, deadline.Token);
            var unicodeAsset = IndependentMarkerHeadAssetStore.Load(unicodeHeadPath, unicodeIdentity,
                unicodeState.FeatureSha256, unicodeHeadHash, deadline.Token);
            check(unicodeAsset.Identity == unicodeIdentity && unicodeAsset.Head.CopyWeights().SequenceEqual(unicodeState.Head.CopyWeights()),
                "Unicode inference asset preserves encoding and weights");
            expectCode(() => IndependentMarkerHeadAssetStore.Load(unicodeHeadPath, identity,
                unicodeState.FeatureSha256, unicodeHeadHash, deadline.Token),
                "head_asset_identity_mismatch", "legacy reader identity cannot select Unicode head");
            var changedIdentity = first.Identity with { EncoderSha256 = new string('Z', 64) };
            expectCode(() => IndependentMarkerHeadAssetStore.Load(headPath, changedIdentity, first.FeatureSha256, headHash, deadline.Token),
                "head_asset_identity_mismatch", "head asset encoder identity mismatch rejected");
            expectCode(() => MarkerTrainingCheckpoint.Load(path, set, new string('0', 64), deadline.Token),
                "training_checkpoint_hash_invalid", "wrong checkpoint hash rejected");
            var wrongIdentity = new MarkerFeatureSet(identity with { DataManifestSha256 = new string('D', 64) }, examples);
            expectCode(() => MarkerTrainingCheckpoint.Load(path, wrongIdentity, sha256, deadline.Token),
                "training_resume_mismatch", "checkpoint data identity mismatch rejected");
            var changed = (byte[])File.ReadAllBytes(path).Clone();
            changed[^33] ^= 1;
            var changedPath = Path.Combine(directory, "tampered.checkpoint");
            File.WriteAllBytes(changedPath, changed);
            expectCode(() => MarkerTrainingCheckpoint.Load(changedPath, set, sha256, deadline.Token),
                "training_checkpoint_hash_invalid", "tampered checkpoint rejected");
            var wrongShape = (byte[])File.ReadAllBytes(path).Clone();
            var countOffset = wrongShape.Length - 32 - first.Head.CopyWeights().Length * sizeof(float) - sizeof(int);
            BinaryPrimitives.WriteInt32LittleEndian(wrongShape.AsSpan(countOffset, 4), 5);
            SHA256.HashData(wrongShape.AsSpan(0, wrongShape.Length - 32))
                .CopyTo(wrongShape.AsSpan(wrongShape.Length - 32));
            var wrongShapePath = Path.Combine(directory, "wrong-shape.checkpoint");
            File.WriteAllBytes(wrongShapePath, wrongShape);
            var wrongShapeHash = Convert.ToHexString(SHA256.HashData(wrongShape));
            expectCode(() => MarkerTrainingCheckpoint.Load(wrongShapePath, set, wrongShapeHash, deadline.Token),
                "training_checkpoint_invalid", "hash-valid wrong checkpoint shape rejected");
        }
        finally
        {
            // This directory is created under the system temp path with a fresh task-specific GUID.
            if (Path.GetDirectoryName(directory) == Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) &&
                Path.GetFileName(directory).StartsWith("sezika-marker-check-", StringComparison.Ordinal) &&
                Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        var malformed = examples[0] with { Features = [[1f], [0f], [-1f]] };
        expectCode(() => IndependentMarkerHeadTrainer.Train(new MarkerFeatureSet(identity, [malformed]), two,
            cancellationToken: deadline.Token), "training_shape_invalid", "marker width mismatch rejected");
        var nonFinite = examples[1] with { Features = [[float.NaN, 0f], [1f, 0f], [0f, 1f]] };
        expectCode(() => IndependentMarkerHeadTrainer.Train(new MarkerFeatureSet(identity, [nonFinite]), two,
            cancellationToken: deadline.Token), "training_value_invalid", "non-finite marker rejected");
    }

    private static MarkerFeatureExample Example(string id, MarkerQuestionType type, string language,
        float[][] features, int target)
    {
        var tokens = Enumerable.Range(1, features.Length + 2).ToArray();
        var positions = Enumerable.Range(1, features.Length).ToArray();
        return new MarkerFeatureExample(id, type, language, tokens, positions, features, target);
    }

    private sealed class TestEncoder : IEncoder
    {
        public float[] Encode(ReadOnlySpan<int> tokenIds, CancellationToken cancellationToken = default)
        {
            var values = new float[tokenIds.Length * 2];
            for (var index = 0; index < tokenIds.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                values[index * 2] = tokenIds[index]; values[index * 2 + 1] = tokenIds[index] * 2;
            }
            return values;
        }
    }

    private static ModernBertEncoder TinyModernBertEncoder(CancellationToken cancellationToken)
    {
        var config = new ModernBertConfig
        {
            VocabularySize = 2_000,
            HiddenSize = 2,
            IntermediateSize = 2,
            LayerCount = 1,
            HeadCount = 1,
            MaxTokens = 1_024,
            GlobalAttentionEvery = 1,
            LocalAttention = 2,
            GlobalRopeTheta = 16_000,
            LocalRopeTheta = 16_000,
            NormEpsilon = 1e-5f,
        };
        return new ModernBertEncoder(config, new ModernBertWeights
        {
            TokenEmbeddings = new float[config.VocabularySize * config.HiddenSize],
            EmbeddingNorm = [1f, 1f],
            FinalNorm = [1f, 1f],
            Layers =
            [
                new ModernBertLayerWeights
                {
                    AttentionNorm = null,
                    Qkv = new float[3 * config.HiddenSize * config.HiddenSize],
                    AttentionOutput = new float[config.HiddenSize * config.HiddenSize],
                    MlpNorm = [1f, 1f],
                    MlpUp = new float[2 * config.IntermediateSize * config.HiddenSize],
                    MlpDown = new float[config.HiddenSize * config.IntermediateSize],
                },
            ],
        }, new EncoderExecutionOptions { Kernel = EncoderKernelMode.Scalar, Deadline = TimeSpan.FromSeconds(5) }, cancellationToken);
    }

    private static string TinyTokenizerJson()
    {
        var builder = new StringBuilder("{\"model\":{\"type\":\"BPE\",\"byte_fallback\":true,\"fuse_unk\":true,\"unk_token\":\"<unk>\",\"vocab\":{\"<pad>\":0,\"<eos>\":1,\"<bos>\":2,\"<unk>\":3,\"<mask>\":4");
        for (var value = 0; value < 256; value++) builder.Append($",\"<0x{value:X2}>\":{1000 + value}");
        builder.Append("},\"merges\":[]}}"); return builder.ToString();
    }
}
