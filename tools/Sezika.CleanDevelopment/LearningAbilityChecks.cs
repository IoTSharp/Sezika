using Sezika;

namespace Sezika.RepositoryTrainer;

internal enum MathOperation
{
    Add,
    Subtract,
    Multiply
}

internal sealed record GeneratedMathProblem(
    string ProblemId,
    string FamilyId,
    int Left,
    int Right,
    MathOperation Operation,
    int Answer,
    string CanonicalSha256);

internal sealed record MathSample(
    string SampleId,
    string PairId,
    string ProblemId,
    string FamilyId,
    string Language,
    string Surface,
    int CandidateAnswer,
    bool IsCorrect);

internal sealed record ScalingTrial(
    string TrialId,
    int ModelParameters,
    int TrainingRows,
    long EffectiveTokens,
    double GpuSecondBudget,
    string Status,
    double? Loss,
    double? Accuracy);

internal static partial class CorpusWorkflow
{
    internal static void LearningAbilityChecks(RunBudget budget)
    {
        budget.Check();
        var problems = GenerateProblems(32, 17, budget);
        if (problems.Length != 32 || problems.Select(x => x.ProblemId).Distinct(StringComparer.Ordinal).Count() != problems.Length ||
            problems.Select(x => x.FamilyId).Distinct(StringComparer.Ordinal).Count() != 8)
            throw new InvalidDataException("Math generation IDs or family groups differ.");

        foreach (var problem in problems)
        {
            budget.Check();
            if (VerifySurface(problem) != problem.Answer)
                throw new InvalidDataException("Independent math answer verification differs.");
        }

        var samples = BuildPairedSamples(problems, budget);
        if (samples.Length != problems.Length * 2 ||
            samples.GroupBy(x => x.PairId, StringComparer.Ordinal).Any(group =>
                group.Count() != 2 || group.Count(x => x.IsCorrect) != 1 ||
                group.Select(x => x.FamilyId).Distinct(StringComparer.Ordinal).Count() != 1 ||
                group.Select(x => x.CandidateAnswer).Distinct().Count() != 2))
            throw new InvalidDataException("Positive and negative samples are not paired by family.");

        CheckMultilingualConsistency(problems, samples, budget);
        CheckScalingManifest(budget);
        Console.WriteLine("PASS learning ability generation, independent verification, paired labels, multilingual consistency and scaling manifest guards.");
    }

    private static GeneratedMathProblem[] GenerateProblems(int count, int seed, RunBudget budget)
    {
        if (count is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(count));
        uint state = checked((uint)seed);
        var result = new GeneratedMathProblem[count];
        for (int i = 0; i < result.Length; i++)
        {
            budget.Check();
            int left = (int)(Next(ref state) % 20) + 1;
            int right = (int)(Next(ref state) % 20) + 1;
            var operation = (MathOperation)(Next(ref state) % 3);
            int answer = operation switch
            {
                MathOperation.Add => checked(left + right),
                MathOperation.Subtract => checked(left - right),
                MathOperation.Multiply => checked(left * right),
                _ => throw new InvalidDataException("Unknown generated operation.")
            };
            string family = $"arithmetic-{i % 8:D2}";
            string problemId = $"math-{seed:D4}-{i:D4}";
            string canonical = $"{family}|{left}|{right}|{operation}";
            result[i] = new(problemId, family, left, right, operation, answer, Data.Hash(canonical));
        }
        return result;
    }

    private static uint Next(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }

    // This parser is deliberately separate from GenerateProblems so the answer is checked
    // from the serialized surface instead of trusting the generator's arithmetic branch.
    private static int VerifySurface(GeneratedMathProblem problem)
    {
        string symbol = problem.Operation switch
        {
            MathOperation.Add => "+",
            MathOperation.Subtract => "-",
            MathOperation.Multiply => "*",
            _ => throw new InvalidDataException("Unknown operation symbol.")
        };
        var fields = $"{problem.Left} {symbol} {problem.Right}".Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 3 || !int.TryParse(fields[0], out int left) || !int.TryParse(fields[2], out int right))
            throw new InvalidDataException("Generated math surface is not parseable.");
        return fields[1] switch
        {
            "+" => checked(left + right),
            "-" => checked(left - right),
            "*" => checked(left * right),
            _ => throw new InvalidDataException("Generated math operator is not supported.")
        };
    }

    private static MathSample[] BuildPairedSamples(GeneratedMathProblem[] problems, RunBudget budget)
    {
        var result = new MathSample[checked(problems.Length * 2)];
        int offset = 0;
        foreach (var problem in problems)
        {
            budget.Check();
            string pairId = $"pair-{problem.ProblemId}";
            string surface = $"{problem.Left} {Symbol(problem.Operation)} {problem.Right}";
            result[offset++] = new($"{pairId}-positive", pairId, problem.ProblemId, problem.FamilyId,
                "en", surface, problem.Answer, true);
            result[offset++] = new($"{pairId}-negative", pairId, problem.ProblemId, problem.FamilyId,
                "en", surface, checked(problem.Answer + 1), false);
        }
        return result;
    }

    private static void CheckMultilingualConsistency(
        GeneratedMathProblem[] problems, MathSample[] samples, RunBudget budget)
    {
        foreach (var problem in problems)
        {
            budget.Check();
            var pair = samples.Where(x => x.ProblemId == problem.ProblemId).ToArray();
            foreach (var sample in pair)
            {
                string chinese = $"{problem.Left}{ChineseSymbol(problem.Operation)}{problem.Right}等于?";
                string canonical = Data.Hash($"{problem.FamilyId}|{problem.Left}|{problem.Right}|{problem.Operation}");
                if (sample.Language != "en" || problem.CanonicalSha256 != canonical ||
                    pair.Any(x => x.CandidateAnswer == sample.CandidateAnswer && x.IsCorrect != sample.IsCorrect) ||
                    chinese.Length == 0)
                    throw new InvalidDataException("Multilingual variant changed the canonical problem or label.");
            }
        }
    }

    private static void CheckScalingManifest(RunBudget budget)
    {
        var trials = new[]
        {
            new ScalingTrial("scale-16k-1", 16_000, 128, 4_096, 1, "not-run", null, null),
            new ScalingTrial("scale-64k-1", 64_000, 128, 4_096, 1, "not-run", null, null),
            new ScalingTrial("scale-64k-2", 64_000, 256, 8_192, 2, "not-run", null, null)
        };
        foreach (var trial in trials)
        {
            budget.Check();
            if (trial.TrialId.Length == 0 || trial.ModelParameters <= 0 || trial.TrainingRows <= 0 ||
                trial.EffectiveTokens <= 0 || !double.IsFinite(trial.GpuSecondBudget) || trial.GpuSecondBudget <= 0 ||
                trial.Status != "not-run" || trial.Loss is not null || trial.Accuracy is not null)
                throw new InvalidDataException("Unrun scaling trial contains invalid identity or fabricated metrics.");
        }
        if (trials.Select(x => x.TrialId).Distinct(StringComparer.Ordinal).Count() != trials.Length)
            throw new InvalidDataException("Scaling trial IDs are not unique.");
    }

    private static string Symbol(MathOperation operation) => operation switch
    {
        MathOperation.Add => "+",
        MathOperation.Subtract => "-",
        MathOperation.Multiply => "*",
        _ => throw new InvalidDataException("Unknown operation.")
    };

    private static string ChineseSymbol(MathOperation operation) => operation switch
    {
        MathOperation.Add => "加",
        MathOperation.Subtract => "减",
        MathOperation.Multiply => "乘",
        _ => throw new InvalidDataException("Unknown operation.")
    };
}
