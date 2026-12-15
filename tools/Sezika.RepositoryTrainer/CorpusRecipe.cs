using Sezika;

namespace Sezika.RepositoryTrainer;

internal static class CorpusRecipe
{
    private const string Civil = "google/civil_comments";
    private const string Emotions = "google-research-datasets/go_emotions";
    internal const string Algorithm = ";choice=" + ChoicePermutation.Algorithm +
        "(seed,variant=epoch);boolean_ce(" + Civil + "," + Emotions + ")=(false:1/24,true:1);other_ce=unit";

    internal static (TrainingRow Row, bool Rotate, float LossWeight) Prepare(
        CorpusRunPlan plan, TrainingRow row, long step, bool training, RunBudget budget)
    {
        budget.Check();
        if (row.Split != "train")
            throw new InvalidDataException("Only training records may enter the training recipe.");
        if (plan.SchemaVersion != 4)
            return (row, training && (step & 1) == 1, 1f);
        if (plan.Schedule != CorpusWorkflow.WeightedSchedule || step < 0 || step >= checked(plan.TrainRecords * plan.Epochs) ||
            string.IsNullOrWhiteSpace(row.Source?.Dataset))
            throw new InvalidDataException("Expected a bounded v4 training step with a pinned source.");

        if (row.Type == MarkerQuestionType.Choice)
        {
            int epoch = checked((int)(step / plan.TrainRecords));
            return (ChoicePermutation.Permute(row, plan.Seed, epoch, budget), false, 1f);
        }
        if (row.Type != MarkerQuestionType.Boolean || row.Source.Dataset is not (Civil or Emotions))
            return (row, false, 1f);

        // For soft labels let q = (t_false / 24, t_true) and Z = sum(q).
        // Cross entropy with q/Z and a loss factor Z gives dL/dlogit = Z*p - q.
        // The optimizer still sees one full update per original record.
        if (row.Candidates is not [{ Id: "false" }, { Id: "true" }] || row.Target.Length != 2 ||
            row.Target[0] is < 0 or > 1 || row.Target[1] is < 0 or > 1 ||
            Math.Abs(row.Target[0] + row.Target[1] - 1f) > 1e-5f)
            throw new InvalidDataException("Expected normalized false/true targets.");
        float negative = row.Target[0] / 24f, positive = row.Target[1];
        float weight = negative + positive;
        if (!float.IsFinite(weight) || weight is <= 0 or > 1)
            throw new InvalidDataException("Invalid class-weighted mass.");
        return (row with { Target = [negative / weight, positive / weight] }, false, weight);
    }

    internal static int Check(RunBudget budget)
    {
        int checks = 0;
        void Require(bool valid)
        {
            budget.Check();
            if (!valid) throw new InvalidDataException($"Recipe check {checks + 1} failed.");
            checks++;
        }
        void Reject(Action action)
        {
            budget.Check();
            try { action(); }
            catch (InvalidDataException) { checks++; return; }
            throw new InvalidDataException("Invalid recipe input accepted.");
        }

        var plan = new CorpusRunPlan(4, "test-v4", "unused", new('0',64), new('0',64), "unused", new('0',64),
            "unused", new('0',40), new('0',40), new('0',40), 17, 2, 6, 8192, 2, 1, 1e-5f, 1e-3f, 0.01f,
            1048576, new('0',32), true) { Schedule = CorpusWorkflow.WeightedSchedule };
        var source = new CorpusRowSource(Civil, "test", "test", new('1',64), "train", 1);
        var row = new TrainingRow("test", Data.Hash("family"), "test", "train", "en", MarkerQuestionType.Boolean,
            "state", "question", [new("false", "no"), new("true", "yes")], [1f, 0f], Data.Hash("test"), 1)
            { Source = source };
        var neg = Prepare(plan, row, 0, true, budget);
        Require(!neg.Rotate && neg.LossWeight == 1f/24 && neg.Row.Target.SequenceEqual(row.Target));
        var pos = Prepare(plan, row with { Target = [0f, 1f] }, 1, true, budget);
        Require(!pos.Rotate && pos.LossWeight == 1f && pos.Row.Target is [0f, 1f]);
        var soft = row with { Target = [0.75f, 0.25f], Source = source with { Dataset = Emotions } };
        var sample = Prepare(plan, soft, 2, true, budget);
        Require(sample.LossWeight == 0.28125f && soft.Target is [0.75f, 0.25f]);
        double loss = -sample.LossWeight * (sample.Row.Target[0] * Math.Log(0.7) + sample.Row.Target[1] * Math.Log(0.3));
        Require(Math.Abs(loss + 0.75/24*Math.Log(0.7) + 0.25*Math.Log(0.3)) < 1e-7);
        Require(Math.Abs(sample.LossWeight * (0.3 - sample.Row.Target[1]) - (0.28125*0.3 - 0.25)) < 1e-7);
        var other = soft with { Source = source with { Dataset = "other" } };
        Require(Prepare(plan, other, 1, true, budget) == (other, false, 1f));
        var score = soft with { Type = MarkerQuestionType.Score, Candidates = [new("0","low"),new("1","high")] };
        Require(Prepare(plan, score, 1, true, budget) == (score, false, 1f));
        var legacy = plan with { SchemaVersion = 3, Schedule = CorpusWorkflow.BalancedSchedule };
        Require(Prepare(legacy, soft, 1, true, budget) == (soft, true, 1f));
        var choice = soft with { Type = MarkerQuestionType.Choice, Candidates = [new("a","first"),new("b","second")] };
        var first = Prepare(plan, choice, 1, true, budget);
        var second = Prepare(plan, choice, 7, true, budget);
        var profile = Prepare(plan, choice, 0, false, budget);
        Require(!first.Rotate && !second.Rotate && first.LossWeight == 1 && second.LossWeight == 1);
        Require(first.Row.Candidates.SequenceEqual(profile.Row.Candidates) &&
            first.Row.Candidates.SequenceEqual(second.Row.Candidates.Reverse()));
        Require(first.Row.Target.SequenceEqual(second.Row.Target.Reverse()) &&
            first.Row.Target[0] == (first.Row.Candidates[0].Id == "a" ? 0.75f : 0.25f));
        Require(Prepare(legacy, choice, 1, true, budget) == (choice, true, 1f));
        Reject(() => Prepare(plan, choice with { Split = "development" }, 0, true, budget));
        Reject(() => Prepare(plan, choice with { Candidates = [new("a","a"),new("a","b")] }, 1, true, budget));
        Reject(() => Prepare(plan, row with { Target = [float.NaN, 1f] }, 0, true, budget));
        Reject(() => Prepare(plan, row with { Candidates = row.Candidates.Reverse().ToArray() }, 0, true, budget));
        Reject(() => Prepare(plan, row with { Source = null }, 0, true, budget));
        Reject(() => Prepare(plan, row, 12, true, budget));
        Reject(() => CorpusWorkflow.Algorithm(plan with { SchemaVersion = 3 }));
        Reject(() => CorpusWorkflow.Algorithm(legacy with { SchemaVersion = 4 }));
        return checks;
    }
}
